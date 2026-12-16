// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.Host.Tests;

public sealed partial class LibraryIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public unsafe void GameCallbackRequiresTheSameLiveCoreWorldEvenBetweenModTicks(bool client, bool hosting)
    {
        using var manager = NewManager(new FakeHost(), new() { Libraries = LibraryTarget.Fixture,
            Side = client ? ManifestSide.Client : ManifestSide.Server });
        if (hosting) manager.StartHosting();
        var driver = new LibraryWorldDriver(manager, client);
        var api = SessionCore.Open(client);
        var role = client && !hosting ? LibraryRole.Client : LibraryRole.Authority;
        if (role == LibraryRole.Client)
        {
            SessionCore.Kind = KilnAbi.WorldClient;
            SessionCore.State = KilnSessionInfo.Remote;
        }
        var state = SessionCore.State;
        SessionCore.Step++;
        Assert.False(driver.InCurrentWorld(&api, role, 1));
        driver.Update(&api, SessionCore.Step, true);
        Assert.True(driver.InCurrentWorld(&api, role, 1));
        Assert.Equal(!client, driver.InDedicatedWorld(&api));
        Assert.False(driver.InCurrentWorld(&api, role == LibraryRole.Client ? LibraryRole.Authority : LibraryRole.Client, 1));
        Assert.False(driver.InCurrentWorld(&api, LibraryRole.None, 1));
        Assert.False(driver.InCurrentWorld(&api, role, 2));
        SessionCore.State = state == KilnSessionInfo.Host ? KilnSessionInfo.Remote : KilnSessionInfo.Host;
        Assert.False(driver.InCurrentWorld(&api, role, 1));
        SessionCore.State = state;
        SessionCore.OnThread = false;
        Assert.False(driver.InCurrentWorld(&api, role, 1));
        SessionCore.OnThread = true;
        ++SessionCore.Current;
        Assert.False(driver.InCurrentWorld(&api, role, 1));
        SessionCore.Reported = SessionCore.Current;
        Assert.False(driver.InCurrentWorld(&api, role, 1));
        ++SessionCore.Serial;
        Assert.False(driver.InCurrentWorld(&api, role, 2));
        driver.Update(&api, ++SessionCore.Step, true);
        Assert.True(driver.InCurrentWorld(&api, role, 2));
        driver.Stopping(SessionCore.Kind, SessionCore.Serial);
        Assert.False(driver.InCurrentWorld(&api, role, 2));
    }
}

public sealed class LibraryGameIngressTests : LibraryGameDispatchHarness
{
    private struct GameAction(LibraryGameSource<uint, uint> function, uint request) : ILibraryOwnedCallback
    {
        internal LibraryResult<uint> Result;
        internal int Calls;
        public void Invoke(LibraryWorld world)
        {
            Calls++;
            Result = function.Dispatch(world, request);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EngineAndConsumerUseOneChainAndAWorldSwitchCannotReuseAnAdmission(bool client)
    {
        var role = client ? LibraryRole.Client : LibraryRole.Authority;
        if (client) Runtime.WorldChanged(role, 1, "client");
        Plan(client ? ManifestSide.Client : ManifestSide.Server,
            GamePackage("orchard", provides: [new("api.harvest", Client: client)], client: client),
            GamePackage("bonus", uses: [new("orchard", "api.harvest", Client: client)], client: client));
        var key = GameKey<uint, uint>("orchard:api.harvest");
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> call = default;
        int originals = 0;
        List<(string?,string?)> owners = [];
        var provider = Stage("orchard", api => source = api.Define(key, amount =>
        {
            ++originals;
            owners.Add((ModContext.CurrentMod?.Info.Id, ModAttribution.FlowedMod?.Info.Id));
            return LibraryAnswer<uint>.Accept(amount * 10);
        }));
        var consumer = Stage("bonus", api =>
        {
            call = api.Bind(key);
            api.Before(key, amount =>
            {
                owners.Add((ModContext.CurrentMod?.Info.Id, ModAttribution.FlowedMod?.Info.Id));
                return amount == 0 ? LibraryGameChange<uint, uint>.Cancel(8) :
                    LibraryGameChange<uint, uint>.Edit(amount + 1);
            });
        });
        Publish();
        Step("bonus", api => Assert.Equal(40u, call.TryCall(api.World, 3).Value), role);
        var mod = provider.Mod.ModContext;
        var previous = ModContext.CurrentMod;
        var flow = ModAttribution.FlowedMod;
        var sync = SynchronizationContext.Current;
        var action = new GameAction(source, 3);
        try
        {
            ModContext.CurrentMod = mod; // Same attribution as the checked game hook, no participant tick frame.
            Assert.False(LibraryExecution.Verified);
            Assert.Equal(LibraryStatus.Unavailable, mod.Libraries.RunGameCallback(role, ref action));
            Runtime.GameSession = (candidate, token) => candidate == role && token == 1;
            ModContext.CurrentMod = consumer.Mod.ModContext;
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, mod.Libraries.RunGameCallback(role, ref action));
            ModContext.CurrentMod = mod;
            using (new LibraryExecution.Observation())
                Assert.Equal(LibraryStatus.WrongThread, mod.Libraries.RunGameCallback(role, ref action));
            Assert.Equal(0, action.Calls);
            Assert.Equal(LibraryStatus.Success, mod.Libraries.RunGameCallback(role, ref action));
            Assert.Equal(1, action.Calls);
            Assert.Equal(40u, action.Result.Value);
            Assert.Equal(2, originals);
            Assert.Equal([("bonus", "bonus"), ("orchard", "orchard"), ("bonus", "bonus"), ("orchard", "orchard")], owners);
            Assert.False(LibraryExecution.Verified);
            Assert.Same(flow, ModAttribution.FlowedMod);
            Assert.Same(sync, SynchronizationContext.Current);
            Assert.Same(mod, ModContext.CurrentMod);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, mod.Libraries.World.Status);
            var canceled = new GameAction(source, 0);
            Assert.Equal(LibraryStatus.Success, mod.Libraries.RunGameCallback(role, ref canceled));
            Assert.Equal(8u, canceled.Result.Value);
            Assert.Equal(2, originals);
            Runtime.WorldChanged(role, 2, "new");
            Runtime.BeginTick(role);
            Assert.Equal(LibraryStatus.StaleGeneration, mod.Libraries.RunGameCallback(role, ref action));
            Assert.Equal(1, action.Calls);
            Assert.Equal(0, provider.Inside);
            provider.Close();
            Assert.Equal(LibraryStatus.StaleGeneration, mod.Libraries.RunGameCallback(role, ref action));
            Assert.Equal(1, action.Calls);
        }
        finally { ModContext.CurrentMod = previous; }
    }

    [Fact]
    public void NestedGameCallbackRejectsMismatchedFlowPreservesOriginAndReadOnlyAndRejectsUnloadingProvider()
    {
        Plan(
            GamePackage("orchard", provides: [
                new("api.harvest", Effect: "mutation"),
                new("api.inspect", Effect: "query"),
            ]),
            GamePackage("caller", uses: [
                new("orchard", "api.harvest", Effect: "mutation"),
                new("orchard", "api.inspect", Effect: "query"),
            ]));

        var harvestKey = GameKey<uint, uint>("orchard:api.harvest");
        var inspectKey = GameKey<uint, uint>("orchard:api.inspect");
        LibraryGameSource<uint, uint> harvestSource = default, inspectSource = default;
        LibraryBinding<uint, uint> callHarvest = default, callInspect = default;
        string? nestedOrigin = null;
        LibraryStatus nestedMutationInQuery = default;
        var harvestRuns = 0;

        var provider = Stage("orchard", api =>
        {
            harvestSource = api.Define(harvestKey, req =>
            {
                harvestRuns++;
                return LibraryAnswer<uint>.Accept(req + 1u);
            });
            inspectSource = api.Define(inspectKey, req =>
            {
                nestedOrigin = api.Origin;
                nestedMutationInQuery = harvestSource.Dispatch(api.World, req).Status;
                return LibraryAnswer<uint>.Accept(req * 2u);
            });
        });

        Stage("caller", api =>
        {
            callHarvest = api.Bind(harvestKey);
            callInspect = api.Bind(inspectKey);
            api.Before(inspectKey, req =>
            {
                // Simulate a nested TypedHooks detour firing during a query callback:
                // 1) Mismatched FlowedMod (still caller) with spoofed CurrentMod (provider) MUST be rejected.
                var prevMod = ModContext.CurrentMod;
                ModContext.CurrentMod = provider.Mod.ModContext;
                try
                {
                    var spoofed = new GameAction(harvestSource, req);
                    Assert.Equal(LibraryStatus.UnauthorizedOrigin,
                        provider.Mod.ModContext.Libraries.RunGameCallback(LibraryRole.Authority, ref spoofed));
                    Assert.Equal(0, spoofed.Calls);

                    // 2) Properly switched attribution (CurrentMod + FlowedMod = provider) enters
                    //    and preserves outer Origin ("caller") and ReadOnly (EffectViolation on mutation).
                    var flow = ModAttribution.Enter(provider.Mod.ModContext);
                    try
                    {
                        var mutAction = new GameAction(harvestSource, req);
                        Assert.Equal(LibraryStatus.Success,
                            provider.Mod.ModContext.Libraries.RunGameCallback(LibraryRole.Authority, ref mutAction));
                        Assert.Equal(LibraryStatus.EffectViolation, mutAction.Result.Status);
                    }
                    finally { ModAttribution.Restore(flow); }
                }
                finally { ModContext.CurrentMod = prevMod; }
                return LibraryGameChange<uint, uint>.Pass();
            });
        });

        Publish();
        Runtime.GameSession = (role, token) => role == LibraryRole.Authority && token == 1;

        Step("caller", api =>
        {
            var res = callInspect.TryCall(api.World, 4u);
            Assert.True(res.Succeeded);
            Assert.Equal(8u, res.Value);

            // External LibraryExecution.ReadOnly must also prevent mutation calls during a tick
            var prevRo = LibraryExecution.ReadOnly;
            LibraryExecution.ReadOnly = true;
            try
            {
                Assert.Equal(LibraryStatus.EffectViolation, callHarvest.TryCall(api.World, 4u).Status);
            }
            finally { LibraryExecution.ReadOnly = prevRo; }
        });

        Assert.Equal("caller", nestedOrigin);
        Assert.Equal(LibraryStatus.EffectViolation, nestedMutationInQuery);
        Assert.Equal(0, harvestRuns);

        // Retiring/unloading ModContext without Participant.Close still yields StaleGeneration (not Pending)
        var prev = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = provider.Mod.ModContext;
            provider.Mod.ModContext.Retire();
            var late = new GameAction(harvestSource, 1u);
            Assert.Equal(LibraryStatus.StaleGeneration,
                provider.Mod.ModContext.Libraries.RunGameCallback(LibraryRole.Authority, ref late));
            Assert.Equal(0, late.Calls);
        }
        finally { ModContext.CurrentMod = prev; }
    }
}
