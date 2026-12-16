// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryGameDispatchTests : LibraryGameDispatchHarness
{
    private const string HarvestId = "orchard:api.harvest";

    [Fact]
    public void ConsumerTryCallAndOwnerDispatchShareExactChainAndOrder()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("harvester", uses: [new("orchard", "api.harvest")]),
            GamePackage("bonus", uses: [new("orchard", "api.harvest")]),
            GamePackage("audit", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> binding = default;
        var trace = new List<string>();
        var originals = 0;

        Stage("orchard", api => source = api.Define(key, req =>
        {
            originals++;
            trace.Add($"orig:{req}:owner={ModContext.CurrentMod?.Info.Id}:origin={api.Origin}:caller={api.Caller}");
            return LibraryAnswer<uint>.Accept(req * 10u);
        }));

        Stage("harvester", api =>
        {
            binding = api.Bind(key);
            Assert.Equal(LibraryStatus.Pending, binding.Status);
            // Register out of priority order and with same-priority ties to prove exact sorting.
            api.Before(key, req => { trace.Add($"B10a:{req}"); return LibraryGameChange<uint, uint>.Edit(req + 1u); }, priority: 10);
            api.Before(key, req => { trace.Add($"B10b:{req}"); return LibraryGameChange<uint, uint>.Pass(); }, priority: 10);
            api.After(key, (req, reply) => trace.Add($"A10a:{req}->{reply}"), priority: 10);
            api.After(key, (req, reply) => trace.Add($"A10b:{req}->{reply}"), priority: 10);
            api.Observe(key, (req, reply) => trace.Add($"O5:{req}->{reply}"), priority: 5);
        });

        Stage("bonus", api =>
        {
            api.Before(key, req => { trace.Add($"B50:{req}"); return LibraryGameChange<uint, uint>.Edit(req + 2u); }, priority: 50);
            api.After(key, (req, reply) => trace.Add($"A50:{req}->{reply}"), priority: 50);
            api.Observe(key, (req, reply) => trace.Add($"O20:{req}->{reply}"), priority: 20);
        });

        Stage("audit", api =>
        {
            api.Before(key, req => { trace.Add($"B0:{req}"); return LibraryGameChange<uint, uint>.Pass(); }, priority: 0);
            api.After(key, (req, reply) => trace.Add($"A0:{req}->{reply}"), priority: 0);
            api.Observe(key, (req, reply) => trace.Add($"O20b:{req}->{reply}"), priority: 20);
        });

        Publish();
        Assert.Equal(LibraryStatus.Success, source.Status);
        Assert.Equal(LibraryStatus.Success, binding.Status);

        // 1. Consumer direct call enters full chain
        LibraryResult<uint> callResult = default;
        Step("harvester", api => callResult = binding.TryCall(api.World, 3u));
        Assert.True(callResult.Succeeded);
        Assert.Equal(60u, callResult.Value);
        Assert.Equal(1, originals);
        Assert.Equal([
            "B50:3", "B10a:5", "B10b:6", "B0:6",
            "orig:6:owner=orchard:origin=harvester:caller=harvester",
            "A0:6->60", "A10b:6->60", "A10a:6->60", "A50:6->60",
            "O20:6->60", "O20b:6->60", "O5:6->60",
        ], trace);

        // 2. Owner-initiated dispatch enters the EXACT same chain
        trace.Clear();
        LibraryResult<uint> dispatchResult = default;
        Step("orchard", api => dispatchResult = source.Dispatch(api.World, 1u));
        Assert.True(dispatchResult.Succeeded);
        Assert.Equal(40u, dispatchResult.Value);
        Assert.Equal(2, originals);
        Assert.Equal([
            "B50:1", "B10a:3", "B10b:4", "B0:4",
            "orig:4:owner=orchard:origin=orchard:caller=orchard",
            "A0:4->40", "A10b:4->40", "A10a:4->40", "A50:4->40",
            "O20:4->40", "O20b:4->40", "O5:4->40",
        ], trace);
        Assert.Empty(Faults);
    }

    [Fact]
    public void HookOnlyFunctionAllowsOwnerDispatchButRejectsConsumerBindAndBorrowedSource()
    {
        string[] hookOnly = ["after", "before", "edit", "observe"];
        Plan(
            GamePackage("orchard", provides: [new("api.harvest", Modes: hookOnly)]),
            GamePackage("consumer", uses: [new("orchard", "api.harvest", Modes: hookOnly)]),
            GamePackage("other", uses: [new("orchard", "api.harvest", Modes: hookOnly)]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> deniedBind = default;
        LibrarySubscription? deniedOverride = null;
        var observed = new List<(uint Req, uint Reply)>();

        Stage("orchard", api => source = api.Define(key, req => LibraryAnswer<uint>.Accept(req + 10u)));
        Stage("consumer", api =>
        {
            deniedBind = api.Bind(key);
            deniedOverride = api.Override(key, (req, orig) => orig.Invoke(req));
            Assert.Equal(LibraryStatus.Pending, api.Before(key, req => LibraryGameChange<uint, uint>.Edit(req + 2u)).Status);
            Assert.Equal(LibraryStatus.Pending, api.Observe(key, (req, reply) => observed.Add((req, reply))).Status);
        });
        Stage("other", _ => { });
        Publish();

        Assert.Equal(LibraryStatus.UnauthorizedOrigin, deniedBind.Status);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, deniedOverride!.Status);

        LibraryWorld orchardWorld = default;
        Step("orchard", api =>
        {
            orchardWorld = api.World;
            var res = source.Dispatch(orchardWorld, 5u);
            Assert.True(res.Succeeded);
            Assert.Equal(17u, res.Value);
        });
        Assert.Equal([(7u, 17u)], observed);

        // Consumer bind cannot call, and source handle cannot be passed to another mod
        Step("consumer", api =>
        {
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, deniedBind.TryCall(api.World, 5u).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, source.Dispatch(api.World, 5u).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, source.Dispatch(orchardWorld, 5u).Status);
        });
        Step("other", api =>
        {
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, source.Dispatch(api.World, 5u).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, source.Dispatch(orchardWorld, 5u).Status);
        });
        // Off-tick rejected
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, source.Dispatch(orchardWorld, 5u).Status);
        Assert.Empty(Faults);
    }

    [Fact]
    public void BeforeCancelShortCircuitsOriginalOverrideAndAfterButRunsReadOnlyObserve()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("blocker", uses: [new("orchard", "api.harvest")]),
            GamePackage("worker", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        var trace = new List<string>();
        var originals = 0;

        Stage("orchard", api => source = api.Define(key, req =>
        {
            originals++;
            trace.Add("orig");
            return LibraryAnswer<uint>.Accept(req + 100u);
        }));

        Stage("blocker", api =>
        {
            api.Before(key, req => { trace.Add($"B100:{req}"); return LibraryGameChange<uint, uint>.Edit(req + 3u); }, priority: 100);
            api.Before(key, req => { trace.Add($"B50-cancel:{req}"); return LibraryGameChange<uint, uint>.Cancel(req * 2u); }, priority: 50);
            api.Observe(key, (req, reply) => trace.Add($"O:{req}->{reply}"), priority: 10);
        });

        Stage("worker", api =>
        {
            api.Before(key, req => { trace.Add($"B10-skipped:{req}"); return LibraryGameChange<uint, uint>.Pass(); }, priority: 10);
            api.Override(key, (req, orig) => { trace.Add("override-skipped"); return orig.Invoke(req); });
            api.After(key, (req, reply) => trace.Add($"after-skipped:{req}->{reply}"), priority: 200);
        });

        Publish();

        LibraryResult<uint> res = default;
        Step("orchard", api => res = source.Dispatch(api.World, 4u));
        Assert.True(res.Succeeded);
        Assert.Equal(LibraryOutcome.Completed, res.Outcome);
        Assert.Equal(14u, res.Value);
        Assert.Equal(0, originals);
        Assert.Equal(["B100:4", "B50-cancel:7", "O:7->14"], trace);
        Assert.Empty(Faults);
    }

    [Fact]
    public void UnauthorizedBeforeEditOrCancelOrInvalidShapeRollsBackDisablesLinkAndContinues()
    {
        // Only "before", "call", "observe" — NO "edit" and NO "cancel"!
        string[] beforeOnly = ["before", "call", "observe"];
        Plan(
            GamePackage("orchard", provides: [
                new("api.harvest", Modes: beforeOnly, InputShape: BoundedU32(1, 50), OutputShape: BoundedU32(1, 50)),
                new("api.editable", Modes: ["before", "call", "cancel", "edit", "observe"], InputShape: BoundedU32(1, 50), OutputShape: BoundedU32(1, 50)),
            ]),
            GamePackage("rogue", uses: [
                new("orchard", "api.harvest", Modes: beforeOnly, InputShape: BoundedU32(1, 50), OutputShape: BoundedU32(1, 50)),
                new("orchard", "api.editable", Modes: ["before", "call", "cancel", "edit", "observe"], InputShape: BoundedU32(1, 50), OutputShape: BoundedU32(1, 50)),
            ]),
            GamePackage("good", uses: [
                new("orchard", "api.harvest", Modes: beforeOnly, InputShape: BoundedU32(1, 50), OutputShape: BoundedU32(1, 50)),
                new("orchard", "api.editable", Modes: ["before", "call", "cancel", "edit", "observe"], InputShape: BoundedU32(1, 50), OutputShape: BoundedU32(1, 50)),
            ]));

        var restricted = GameKey<uint, uint>(HarvestId);
        var editable = GameKey<uint, uint>("orchard:api.editable");
        LibraryBinding<uint, uint> callRestricted = default, callEditable = default;
        LibrarySubscription? unauthEdit = null, unauthCancel = null, badEditShape = null, badCancelShape = null, throwing = null;
        var seenRestricted = new List<(uint Req, uint Reply)>();
        var seenEditable = new List<(uint Req, uint Reply)>();

        Stage("orchard", api =>
        {
            api.Define(restricted, req => LibraryAnswer<uint>.Accept(req + 1u));
            api.Define(editable, req => LibraryAnswer<uint>.Accept(req + 2u));
        });

        Stage("rogue", api =>
        {
            unauthEdit = api.Before(restricted, _ => LibraryGameChange<uint, uint>.Edit(20u), priority: 30);
            unauthCancel = api.Before(restricted, _ => LibraryGameChange<uint, uint>.Cancel(25u), priority: 20);
            badEditShape = api.Before(editable, _ => LibraryGameChange<uint, uint>.Edit(999u), priority: 30); // exceeds max 50
            badCancelShape = api.Before(editable, _ => LibraryGameChange<uint, uint>.Cancel(999u), priority: 20); // exceeds max 50
            throwing = api.Before(editable, _ => throw new InvalidOperationException("boom"), priority: 10);
        });

        Stage("good", api =>
        {
            callRestricted = api.Bind(restricted);
            callEditable = api.Bind(editable);
            api.Before(editable, req => LibraryGameChange<uint, uint>.Edit(req + 5u), priority: 40);
            api.Observe(restricted, (req, reply) => seenRestricted.Add((req, reply)));
            api.Observe(editable, (req, reply) => seenEditable.Add((req, reply)));
        });

        Publish();

        Step("good", api =>
        {
            // Unauthorized edit and cancel on restricted are ignored & disabled; original receives untouched 10u
            var r1 = callRestricted.TryCall(api.World, 10u);
            Assert.True(r1.Succeeded);
            Assert.Equal(11u, r1.Value);

            // Out-of-bounds edit, out-of-bounds cancel, and throw on editable are ignored & disabled; valid +5u edit survives!
            var r2 = callEditable.TryCall(api.World, 10u);
            Assert.True(r2.Succeeded);
            Assert.Equal(17u, r2.Value);

            // Invalid caller input rejected before any hook runs
            var badIn = callEditable.TryCall(api.World, 0u);
            Assert.Equal(LibraryStatus.InvalidRequest, badIn.Status);
            Assert.Equal(LibraryOutcome.NeverEntered, badIn.Outcome);
        });

        Assert.Equal([(10u, 11u)], seenRestricted);
        Assert.Equal([(15u, 17u)], seenEditable);
        Assert.Equal(LibraryStatus.InvalidResponse, unauthEdit!.Status);
        Assert.Equal(LibrarySubscriptionState.Disabled, unauthEdit.Readiness.State);
        Assert.Equal(LibraryStatus.InvalidResponse, unauthCancel!.Status);
        Assert.Equal(LibraryStatus.InvalidResponse, badEditShape!.Status);
        Assert.Equal(LibraryStatus.InvalidResponse, badCancelShape!.Status);
        Assert.Equal(LibraryStatus.ProviderFault, throwing!.Status);
        Assert.Equal(5, Faults.Count);
        Assert.All(Faults, f => Assert.Equal("rogue", f.Owner));

        // Second call does not re-run any disabled rogue hook
        Step("good", api =>
        {
            Assert.Equal(11u, callRestricted.TryCall(api.World, 10u).Value);
            Assert.Equal(17u, callEditable.TryCall(api.World, 10u).Value);
        });
        Assert.Equal(5, Faults.Count);
    }

    [Fact]
    public void OverrideWinnerRunsLatestWithOnceOnlyOriginalSameThreadProviderContextAndValidation()
    {
        Plan(
            GamePackage("orchard", provides: [
                new("api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 500)),
                new("api.helper", Effect: "query"),
            ]),
            GamePackage("first", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 500))]),
            GamePackage("winner", uses: [
                new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 500)),
                new("orchard", "api.helper", Effect: "query"),
            ]),
            GamePackage("caller", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 500))]));

        var key = GameKey<uint, uint>(HarvestId);
        var helperKey = GameKey<uint, uint>("orchard:api.helper");
        LibraryBinding<uint, uint> callHarvest = default, callHelper = default;
        LibraryOriginal<uint, uint> escaped = default;
        LibraryAnswer<uint> secondCall = default, workerCall = default, nestedCall = default, invalidCall = default;
        var originalCalls = 0;
        var firstRuns = 0;
        string? origContext = null;
        var afterSeen = new List<(uint Req, uint Reply)>();

        Stage("orchard", api =>
        {
            api.Define(key, req =>
            {
                originalCalls++;
                origContext = $"{ModContext.CurrentMod?.Info.Id}/{ModAttribution.FlowedMod?.Info.Id}/{ReferenceEquals(SynchronizationContext.Current, ModContext.CurrentMod?.Scheduler.SynchronizationContext)}/{api.Origin}/{api.Caller}";
                return LibraryAnswer<uint>.Accept(req * 3u);
            });
            api.Define(helperKey, req =>
            {
                // Attempting to use the captured original from a nested call into another mod/member must fail
                nestedCall = escaped.Invoke(req);
                return LibraryAnswer<uint>.Accept(req);
            });
        });

        // Higher priority (500) registered FIRST; latest registered (-500) must win!
        Stage("first", api => api.Override(key, (req, _) =>
        {
            firstRuns++;
            return LibraryAnswer<uint>.Accept(77u);
        }, priority: 500));

        Stage("winner", api =>
        {
            callHelper = api.Bind(helperKey);
            api.Override(key, (req, original) =>
            {
                escaped = original;
                // Wrong thread rejected without invoking original
                var t = new Thread(() => workerCall = original.Invoke(req));
                t.Start();
                Assert.True(t.Join(TimeSpan.FromSeconds(5)));

                // Nested call into another member masks the outer override frame
                Assert.True(callHelper.TryCall(api.World, req).Succeeded);

                // Invalid input shape rejected without invoking original
                invalidCall = original.Invoke(0u);

                // First valid invocation succeeds once as provider
                var first = original.Invoke(req + 1u);
                Assert.True(first.TryGetValue(out var origVal));
                Assert.Equal((req + 1u) * 3u, origVal);

                // Second invocation is refused (once-only)
                secondCall = original.Invoke(req + 2u);
                return LibraryAnswer<uint>.Accept(origVal + 5u);
            }, priority: -500);
        });

        Stage("caller", api =>
        {
            callHarvest = api.Bind(key);
            api.After(key, (req, reply) => afterSeen.Add((req, reply)));
        });

        Publish();

        LibraryResult<uint> result = default;
        Step("caller", api => result = callHarvest.TryCall(api.World, 10u));

        Assert.True(result.Succeeded);
        Assert.Equal(38u, result.Value); // (10 + 1) * 3 + 5
        Assert.Equal(1, originalCalls);
        Assert.Equal(0, firstRuns);
        Assert.Equal("orchard/orchard/True/caller/winner", origContext);
        Assert.False(workerCall.IsAccepted());
        Assert.False(nestedCall.IsAccepted());
        Assert.False(invalidCall.IsAccepted());
        Assert.False(secondCall.IsAccepted());
        Assert.Equal([(10u, 38u)], afterSeen);

        // Escaped original handle after winner returned must not invoke original
        Assert.False(escaped.Invoke(10u).IsAccepted());
        Assert.Equal(1, originalCalls);
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData("throw-before")]
    [InlineData("invalid-before")]
    [InlineData("throw-after")]
    [InlineData("invalid-after")]
    public void OverrideFailurePreservesOnceOnlyOriginalOrFallsBackOnceAndPromotesEarlierOnNextCall(string mode)
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]),
            GamePackage("prior", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]),
            GamePackage("broken", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]),
            GamePackage("watcher", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibrarySubscription? brokenSub = null;
        var originalCalls = 0;
        var priorCalls = 0;
        var afterValues = new List<uint>();
        var observeValues = new List<uint>();

        Stage("orchard", api => source = api.Define(key, req =>
        {
            originalCalls++;
            return LibraryAnswer<uint>.Accept(req + 20u);
        }));

        Stage("prior", api => api.Override(key, (req, _) =>
        {
            priorCalls++;
            return LibraryAnswer<uint>.Accept(99u);
        }));

        Stage("broken", api => brokenSub = api.Override(key, (req, original) =>
        {
            if (mode is "throw-after" or "invalid-after")
            {
                var orig = original.Invoke(req);
                Assert.True(orig.IsAccepted());
            }
            if (mode is "throw-before" or "throw-after")
                throw new InvalidOperationException("override failed");
            return LibraryAnswer<uint>.Accept(999u); // invalid output (> 100)
        }));

        Stage("watcher", api =>
        {
            api.After(key, (_, reply) => afterValues.Add(reply));
            api.Observe(key, (_, reply) => observeValues.Add(reply));
        });

        Publish();

        // First call: broken fails -> disabled, original ran EXACTLY ONCE (never twice!), result is original's 30u, after & observe saw 30u
        LibraryResult<uint> first = default;
        Step("orchard", api => first = source.Dispatch(api.World, 10u));
        Assert.True(first.Succeeded);
        Assert.Equal(30u, first.Value);
        Assert.Equal(1, originalCalls);
        Assert.Equal(0, priorCalls);
        Assert.Equal([30u], afterValues);
        Assert.Equal([30u], observeValues);
        Assert.Equal(LibrarySubscriptionState.Disabled, brokenSub!.Readiness.State);
        Assert.Equal(("broken", HarvestId, mode.StartsWith("throw", StringComparison.Ordinal) ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse), Assert.Single(Faults));

        // Second call: broken is disabled, so prior is now the live winner!
        LibraryResult<uint> second = default;
        Step("orchard", api => second = source.Dispatch(api.World, 10u));
        Assert.True(second.Succeeded);
        Assert.Equal(99u, second.Value);
        Assert.Equal(1, originalCalls);
        Assert.Equal(1, priorCalls);
        Assert.Equal([30u, 99u], afterValues);
        Assert.Equal([30u, 99u], observeValues);
        Assert.Single(Faults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProviderFaultInsideOriginalViaOverrideFaultsProviderNotOverrideAndCannotBeSwallowed(bool throws)
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]),
            GamePackage("wrapper", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]),
            GamePackage("watcher", uses: [new("orchard", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryBinding<uint, uint> callHarvest = default;
        LibrarySubscription? wrapperSub = null;
        var afterCalls = 0;
        var observeCalls = 0;

        Stage("orchard", api => api.Define(key, _ =>
            throws ? throw new InvalidOperationException("provider exploded") : LibraryAnswer<uint>.Accept(999u)));

        Stage("wrapper", api => wrapperSub = api.Override(key, (req, original) =>
        {
            var ans = original.Invoke(req);
            Assert.False(ans.IsAccepted());
            Assert.False(ans.IsRejected());
            // Even if wrapper tries to fabricate an answer, provider fault outranks it!
            return LibraryAnswer<uint>.Accept(50u);
        }));

        Stage("watcher", api =>
        {
            callHarvest = api.Bind(key);
            api.After(key, (_, _) => afterCalls++);
            api.Observe(key, (_, _) => observeCalls++);
        });

        Publish();

        LibraryResult<uint> res = default;
        Step("watcher", api => res = callHarvest.TryCall(api.World, 10u));
        var expected = throws ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse;
        Assert.Equal(expected, res.Status);
        Assert.Equal(LibraryOutcome.Uncertain, res.Outcome);
        Assert.Equal(0, afterCalls);
        Assert.Equal(0, observeCalls);
        Assert.Equal(("orchard", HarvestId, expected), Assert.Single(Faults));
        // Next call sees faulted provider member as Unavailable
        Step("watcher", api => Assert.Equal(LibraryStatus.Unavailable, callHarvest.TryCall(api.World, 10u).Status));
        Assert.Equal(LibraryStatus.Unavailable, wrapperSub!.Status);
    }

    [Fact]
    public void RejectFromOriginalOrOverrideReturnsRejectedAndSkipsAfterAndObserve()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("wrapper", uses: [new("orchard", "api.harvest")]),
            GamePackage("caller", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryBinding<uint, uint> callHarvest = default;
        LibrarySubscription? overrideSub = null;
        var afterCalls = 0;
        var observeCalls = 0;

        Stage("orchard", api => api.Define(key, _ => LibraryAnswer<uint>.Reject()));
        Stage("wrapper", api => overrideSub = api.Override(key, (_, _) => LibraryAnswer<uint>.Reject()));
        Stage("caller", api =>
        {
            callHarvest = api.Bind(key);
            api.After(key, (_, _) => afterCalls++);
            api.Observe(key, (_, _) => observeCalls++);
        });

        Publish();

        // Override rejects
        Step("caller", api =>
        {
            var r = callHarvest.TryCall(api.World, 5u);
            Assert.Equal(LibraryStatus.Rejected, r.Status);
            Assert.Equal(LibraryOutcome.Completed, r.Outcome);
        });
        // Remove override; original rejects
        overrideSub!.Dispose();
        Step("caller", api =>
        {
            var r = callHarvest.TryCall(api.World, 5u);
            Assert.Equal(LibraryStatus.Rejected, r.Status);
            Assert.Equal(LibraryOutcome.Completed, r.Outcome);
        });
        Assert.Equal(0, afterCalls);
        Assert.Equal(0, observeCalls);
        Assert.Empty(Faults);
    }

    [Fact]
    public void AfterAndObserveFaultsDisableOnlyTheFailingLinkAndPreserveCompletedReply()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("bad", uses: [new("orchard", "api.harvest")]),
            GamePackage("good", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibrarySubscription? badAfter = null, badObserve = null;
        var trace = new List<string>();

        Stage("orchard", api => source = api.Define(key, req => LibraryAnswer<uint>.Accept(req + 1u)));
        Stage("bad", api =>
        {
            badAfter = api.After(key, (_, _) => throw new InvalidOperationException("after fail"), priority: 10);
            badObserve = api.Observe(key, (_, _) => throw new InvalidOperationException("observe fail"), priority: 10);
        });
        Stage("good", api =>
        {
            api.After(key, (req, reply) => trace.Add($"A:{req}->{reply}"), priority: 20);
            api.Observe(key, (req, reply) => trace.Add($"O:{req}->{reply}"), priority: 5);
        });

        Publish();

        Step("orchard", api =>
        {
            var r = source.Dispatch(api.World, 7u);
            Assert.True(r.Succeeded);
            Assert.Equal(8u, r.Value);
        });
        Assert.Equal(["A:7->8", "O:7->8"], trace);
        Assert.Equal(LibrarySubscriptionState.Disabled, badAfter!.Readiness.State);
        Assert.Equal(LibrarySubscriptionState.Disabled, badObserve!.Readiness.State);
        Assert.Equal(2, Faults.Count);
        Assert.All(Faults, f => Assert.Equal(("bad", HarvestId, LibraryStatus.ProviderFault), f));
    }

    [Fact]
    public void QueryAndObserveAndDeferredObserveCannotEscalateIntoMutationGameFunction()
    {
        Plan(
            GamePackage("orchard", provides: [
                new("api.harvest", Effect: "mutation"),
                new("api.inspect", Effect: "query"),
            ]),
            GamePackage("spy", uses: [
                new("orchard", "api.harvest", Effect: "mutation"),
                new("orchard", "api.inspect", Effect: "query"),
            ]));

        var harvestKey = GameKey<uint, uint>(HarvestId);
        var inspectKey = GameKey<uint, uint>("orchard:api.inspect");
        LibraryBinding<uint, uint> callHarvest = default, callInspect = default;
        var harvestRuns = 0;
        var attempts = new List<LibraryStatus>();

        Stage("orchard", api =>
        {
            api.Define(harvestKey, req =>
            {
                harvestRuns++;
                return LibraryAnswer<uint>.Accept(req + 1u);
            });
            api.Define(inspectKey, req => LibraryAnswer<uint>.Accept(req * 2u));
        });

        Stage("spy", api =>
        {
            callHarvest = api.Bind(harvestKey);
            callInspect = api.Bind(inspectKey);

            // Inside query gameFunction's Before, calling a mutation must fail with EffectViolation
            api.Before(inspectKey, req =>
            {
                attempts.Add(callHarvest.TryCall(api.World, req).Status);
                return LibraryGameChange<uint, uint>.Pass();
            });

            // Inside mutation gameFunction's Observe, calling a mutation (direct OR via Post) must fail with EffectViolation,
            // while calling a query gameFunction succeeds!
            api.Observe(harvestKey, (req, _) =>
            {
                attempts.Add(callHarvest.TryCall(api.World, req).Status); // Reentrant or EffectViolation (EffectViolation checked first!)
                Assert.Equal(LibraryStatus.Success, api.Post(api.World, w =>
                    attempts.Add(callHarvest.TryCall(w, req).Status)));
                var q = callInspect.TryCall(api.World, req);
                Assert.True(q.Succeeded);
                Assert.Equal(req * 2u, q.Value);
            });
        });

        Publish();

        Step("spy", api => Assert.Equal(4u, callInspect.TryCall(api.World, 2u).Value));
        Assert.Equal([LibraryStatus.EffectViolation], attempts);
        Assert.Equal(0, harvestRuns);

        attempts.Clear();
        Step("spy", api => Assert.Equal(6u, callHarvest.TryCall(api.World, 5u).Value));
        // Drain spy's posted continuation from Observe
        Step("spy", _ => { });
        Assert.Equal(1, harvestRuns);
        // Observe attempted direct harvest (EffectViolation), Inspect.Before inside Observe attempted harvest (EffectViolation),
        // and deferred Post from Observe attempted harvest (EffectViolation)
        Assert.Equal([LibraryStatus.EffectViolation, LibraryStatus.EffectViolation, LibraryStatus.EffectViolation], attempts);
        Assert.Empty(Faults);
    }

    [Fact]
    public void ClientRoleAndAuthorityRoleEnforcePerWorldIsolation()
    {
        Plan(ManifestSide.Both,
            GamePackage("orchard", provides: [
                new("api.harvest", Client: false),
                new("hud.banner", Effect: "query", Client: true, Input: "u32", Output: "bool", Units: "bannerShown"),
            ], both: true),
            GamePackage("viewer", uses: [
                new("orchard", "api.harvest", Client: false),
                new("orchard", "hud.banner", Effect: "query", Client: true, Input: "u32", Output: "bool", Units: "bannerShown"),
            ], both: true));

        var authKey = GameKey<uint, uint>(HarvestId);
        var clientKey = GameKey<uint, bool>("orchard:hud.banner");
        LibraryBinding<uint, uint> callAuth = default;
        LibraryBinding<uint, bool> callClient = default;

        Stage("orchard", api =>
        {
            api.Define(authKey, req => LibraryAnswer<uint>.Accept(req + 1u));
            api.Define(clientKey, req => LibraryAnswer<bool>.Accept(req > 0u));
        });
        Stage("viewer", api =>
        {
            callAuth = api.Bind(authKey);
            callClient = api.Bind(clientKey);
        });
        Publish();

        Runtime.WorldChanged(LibraryRole.Client, 1, "client-world");

        Step("viewer", api =>
        {
            Assert.Equal(11u, callAuth.TryCall(api.World, 10u).Value);
            Assert.Equal(LibraryStatus.WrongRole, callClient.TryCall(api.World, 10u).Status);
        }, LibraryRole.Authority);

        Step("viewer", api =>
        {
            Assert.True(callClient.TryCall(api.World, 10u).Value);
            Assert.Equal(LibraryStatus.WrongRole, callAuth.TryCall(api.World, 10u).Status);
        }, LibraryRole.Client);

        Assert.Empty(Faults);
    }

    [Fact]
    public void ReentrancyIsBlockedAcrossAllPhasesAndNestedOverrideChainsRespectDepthLimit()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("caller", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> binding = default;
        var reentrant = new List<LibraryStatus>();

        Stage("orchard", api => source = api.Define(key, req =>
        {
            reentrant.Add(source.Dispatch(api.World, req).Status);
            return LibraryAnswer<uint>.Accept(req + 1u);
        }));

        Stage("caller", api =>
        {
            binding = api.Bind(key);
            api.Before(key, req =>
            {
                reentrant.Add(binding.TryCall(api.World, req).Status);
                return LibraryGameChange<uint, uint>.Pass();
            });
            api.Override(key, (req, orig) =>
            {
                reentrant.Add(binding.TryCall(api.World, req).Status);
                return orig.Invoke(req);
            });
            api.After(key, (req, _) => reentrant.Add(binding.TryCall(api.World, req).Status));
        });

        Publish();

        Step("caller", api => Assert.Equal(6u, binding.TryCall(api.World, 5u).Value));
        Assert.Equal([LibraryStatus.Reentrant, LibraryStatus.Reentrant, LibraryStatus.Reentrant, LibraryStatus.Reentrant], reentrant);
        Assert.Equal("Reentrant", Owner("orchard").Members[HarvestId].LastCallRefusal?.Reason);
        Assert.Empty(Faults);
    }

    [Fact]
    public void DeepNestedOverridesCallingOriginalHitDepthLimitWithoutStackOverflow()
    {
        // Build 34 distinct gameFunctions where each override calls original, and each original calls the next.
        const int total = 34;
        var specs = Enumerable.Range(0, total).Select(i => new GameMemberSpec($"api.step{i}")).ToArray();
        var uses = Enumerable.Range(0, total).Select(i => new GameUseSpec("chain", $"api.step{i}")).ToArray();
        Plan(
            GamePackage("chain", provides: specs),
            GamePackage("wrapper", uses: uses));

        var bindings = new LibraryBinding<uint, uint>[total];
        var sources = new LibraryGameSource<uint, uint>[total];
        var statuses = new LibraryStatus[total];

        Stage("chain", api =>
        {
            for (int i = 0; i < total; i++)
            {
                int idx = i;
                var key = GameKey<uint, uint>($"chain:api.step{idx}");
                sources[idx] = api.Define(key, req =>
                {
                    if (idx + 1 < total)
                    {
                        var next = sources[idx + 1].Dispatch(api.World, req + 1u);
                        statuses[idx + 1] = next.Status;
                        if (next.Succeeded) return LibraryAnswer<uint>.Accept(next.Value);
                    }
                    return LibraryAnswer<uint>.Accept(req);
                });
            }
        });

        Stage("wrapper", api =>
        {
            for (int i = 0; i < total; i++)
            {
                var key = GameKey<uint, uint>($"chain:api.step{i}");
                bindings[i] = api.Bind(key);
                api.Override(key, (req, orig) => orig.Invoke(req));
            }
        });

        Publish();

        LibraryResult<uint> root = default;
        Step("wrapper", api => root = bindings[0].TryCall(api.World, 0u));
        Assert.True(root.Succeeded);
        // Depth 0..31 succeed (32 active calls); step 32 exceeds DepthLimit (32) cleanly!
        Assert.Equal(31u, root.Value);
        Assert.Equal(LibraryStatus.DepthExceeded, statuses[32]);
        Assert.Equal(LibraryStatus.Success, statuses[31]);
        Assert.Empty(Faults);
    }

    [Fact]
    public void UnsupportedStagesMulticastForeignAndAsyncVoidHooksAreRejected()
    {
        string[] callAndBefore = ["before", "call"];
        Plan(
            GamePackage("orchard", provides: [new("api.harvest", Modes: callAndBefore)]),
            GamePackage("consumer", uses: [new("orchard", "api.harvest", Modes: callAndBefore)]));

        var key = GameKey<uint, uint>(HarvestId);
        var foreignList = new List<uint>();

        Stage("orchard", api => api.Define(key, req => LibraryAnswer<uint>.Accept(req)));
        Stage("consumer", api =>
        {
            // Unsupported stages rejected
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.After(key, (_, _) => { }).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Observe(key, (_, _) => { }).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Override(key, (req, orig) => orig.Invoke(req)).Status);

            // Multicast delegate rejected
            Func<uint, LibraryGameChange<uint, uint>> multi = _ => LibraryGameChange<uint, uint>.Pass();
            multi += _ => LibraryGameChange<uint, uint>.Pass();
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Before(key, multi).Status);

            // Undeclared member rejected
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Before(new LibraryGameFunction<uint, uint>("orchard:api.missing", key.Contract), _ => LibraryGameChange<uint, uint>.Pass()).Status);

            // Contract mismatch rejected
            Assert.Equal(LibraryStatus.ContractMismatch, api.Before(key with { Contract = key.Contract + " " }, _ => LibraryGameChange<uint, uint>.Pass()).Status);
        });

        Publish();

        // Also verify multicast & async void on After/Observe are rejected when modes allow them
        Plan(
            GamePackage("grove", provides: [new("api.pick")]),
            GamePackage("picker", uses: [new("grove", "api.pick")]));
        var pickKey = GameKey<uint, uint>("grove:api.pick");
        Stage("grove", api => api.Define(pickKey, req => LibraryAnswer<uint>.Accept(req)));
        Stage("picker", api =>
        {
            Action<uint, uint> multiAfter = (_, _) => { };
            multiAfter += (_, _) => { };
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.After(pickKey, multiAfter).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Observe(pickKey, multiAfter).Status);

            Action<uint, uint> asyncVoid = async (_, _) => await Task.Yield();
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.After(pickKey, asyncVoid).Status);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, api.Observe(pickKey, asyncVoid).Status);

            // Foreign BCL target/method rejected
            Action<uint, uint> foreign = (_, r) => foreignList.Add(r); // owned lambda ok
            Assert.Equal(LibraryStatus.Pending, api.Observe(pickKey, foreign).Status);
        });
        Publish();
        Assert.Empty(Faults);
    }

    [Fact]
    public void DefineRejectsMissingDuplicateLateForeignOrMulticastOriginals()
    {
        Plan(GamePackage("orchard", provides: [new("api.harvest")]));
        var key = GameKey<uint, uint>(HarvestId);

        // Missing Define fails Configure
        Assert.Throws<InvalidOperationException>(() => Stage("orchard", _ => { }));
        Assert.Equal(["orchard"], Finish());

        // Duplicate Define fails Configure
        Plan(GamePackage("orchard", provides: [new("api.harvest")]));
        Assert.Throws<InvalidOperationException>(() => Stage("orchard", api =>
        {
            api.Define(key, req => LibraryAnswer<uint>.Accept(req));
            api.Define(key, req => LibraryAnswer<uint>.Accept(req));
        }));
        Assert.Equal(["orchard"], Finish());

        // Foreign original (BCL / Kiln.Api method) rejected
        Plan(GamePackage("orchard", provides: [new("api.harvest")]));
        Assert.Throws<InvalidOperationException>(() => Stage("orchard", api =>
            api.Define(key, LibraryAnswer<uint>.Accept)));
        Assert.Equal(["orchard"], Finish());

        // Late Define on tick rejected
        Plan(GamePackage("orchard", provides: [new("api.harvest")]));
        Stage("orchard", api => api.Define(key, req => LibraryAnswer<uint>.Accept(req)));
        Publish();
        Step("orchard", api => Assert.Throws<InvalidOperationException>(() =>
            api.Define(key, req => LibraryAnswer<uint>.Accept(req))));
    }

    [Fact]
    public void DeclareGameAdapterRejectsOrdinaryModAndCallerSuppliedDelegates()
    {
        Plan(GamePackage("orchard", provides: [
            new("api.harvest"),
            new("api.quote", Effect: "query", Kind: "call"),
        ]));
        var key = GameKey<uint, uint>(HarvestId);
        var callKey = CallKey<uint, uint>("orchard:api.quote");

        // Ordinary mod lambda is rejected by DefineGameAdapter (must use Define, never trusted adapter path)
        Assert.Throws<InvalidOperationException>(() => Stage("orchard", api =>
        {
            api.Provide(callKey, req => LibraryAnswer<uint>.Accept(req));
            api.DefineGameAdapter(key, req => LibraryAnswer<uint>.Accept(req));
        }));
        Assert.Equal(["orchard"], Finish());

        // Foreign BCL / Kiln.Api delegate is rejected by DefineGameAdapter
        Plan(GamePackage("orchard", provides: [
            new("api.harvest"),
            new("api.quote", Effect: "query", Kind: "call"),
        ]));
        Assert.Throws<InvalidOperationException>(() => Stage("orchard", api =>
        {
            api.Provide(callKey, req => LibraryAnswer<uint>.Accept(req));
            api.DefineGameAdapter(key, LibraryAnswer<uint>.Accept);
        }));
        Assert.Equal(["orchard"], Finish());

        // Non-gameFunction descriptor is rejected directly on Participant.DeclareGameAdapter
        Plan(GamePackage("orchard", provides: [
            new("api.harvest"),
            new("api.quote", Effect: "query", Kind: "call"),
        ]));
        Assert.Throws<InvalidOperationException>(() => Stage("orchard", api =>
        {
            var participant = Owner("orchard");
            participant.DeclareGameAdapter<uint, uint>(
                new(callKey.Id, callKey.Contract, "call"),
                new Func<uint, LibraryAnswer<uint>>(req => LibraryAnswer<uint>.Accept(req)));
        }));
        Assert.Equal(["orchard"], Finish());
    }

    [Fact]
    public void FaultReporterRunsSuspendedAndCannotEscalateOrBreakCompletedDispatch()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("bad", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> badBind = default;
        LibraryStatus nestedInReporter = default;
        string? originInReporter = "unset";

        Stage("orchard", api => source = api.Define(key, req => LibraryAnswer<uint>.Accept(req + 10u)));
        Stage("bad", api =>
        {
            badBind = api.Bind(key);
            api.Before(key, _ => throw new InvalidOperationException("bad before"));
        });
        Publish();

        Step("orchard", api =>
        {
            ReportingFault = () =>
            {
                originInReporter = api.Origin;
                nestedInReporter = badBind.TryCall(api.World, 1u).Status;
                throw new IOException("fault log offline");
            };
            var res = source.Dispatch(api.World, 5u);
            Assert.True(res.Succeeded);
            Assert.Equal(15u, res.Value);
        });

        Assert.Null(originInReporter);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, nestedInReporter);
        Assert.Equal(("bad", HarvestId, LibraryStatus.ProviderFault), Assert.Single(Faults));
    }
}
