// SPDX-License-Identifier: MIT
#pragma warning disable KILNX035
#pragma warning disable KILNX036
using System.Reflection;
using Xunit;

namespace Kiln.Hooks.Tests;

[Collection("kiln.hooks state")]
public sealed class CommunityGameRegistryTests : IDisposable
{
    private static readonly Assembly ApiAssembly = typeof(ModInfo).Assembly;
    private static readonly Type CatalogType = ApiAssembly.GetType("Kiln.LibraryGameCatalog", throwOnError: true)!;
    private static readonly Type RowType = ApiAssembly.GetType("Kiln.LibraryGameRow", throwOnError: true)!;
    private static readonly MethodInfo AttachMethod = CatalogType.GetMethod("Attach", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    private static readonly MethodInfo DetachMethod = CatalogType.GetMethod("Detach", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    private static readonly ConstructorInfo RowCtor = RowType.GetConstructor([
        typeof(string), typeof(string), typeof(string), typeof(LibraryRole),
        typeof(string[]), typeof(string), typeof(string[]), typeof(string[]),
    ])!;

    private readonly List<ModContext> _created = [];

    public CommunityGameRegistryTests() => FakeGameFunctions.Uninstall();

    public void Dispose()
    {
        foreach (var mod in _created)
        {
            Detach(mod);
            TestMods.Retire(mod);
        }
        _created.Clear();
        FakeGameFunctions.Uninstall();
    }

    private ModContext MakeMod(string id, bool advanced = true)
    {
        var mod = TestMods.Make(id, advanced);
        _created.Add(mod);
        return mod;
    }

    private static object MakeRow(
        string id = "orchard:api.harvest",
        string owner = "orchard",
        string version = "1.0.0",
        LibraryRole role = LibraryRole.Authority,
        string[]? modes = null,
        string state = "resolved",
        string[]? subscribers = null,
        string[]? overrides = null) =>
        RowCtor.Invoke([
            id,
            owner,
            version,
            role,
            modes ?? ["after", "before", "call", "cancel", "edit", "observe", "override"],
            state,
            subscribers ?? [],
            overrides ?? [],
        ]);

    private static void Attach(ModContext owner, Func<object[]> snapshot)
    {
        var typedFactory = typeof(CommunityGameRegistryTests)
            .GetMethod(nameof(CreateTypedSnapshot), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(RowType)
            .Invoke(null, [snapshot])!;
        AttachMethod.Invoke(null, [owner, typedFactory]);
    }

    private static Func<TRow[]> CreateTypedSnapshot<TRow>(Func<object[]> raw) =>
        () =>
        {
            var items = raw();
            var typed = new TRow[items.Length];
            for (var i = 0; i < items.Length; i++) typed[i] = (TRow)items[i];
            return typed;
        };

    private static void Detach(ModContext owner) => DetachMethod.Invoke(null, [owner]);

    [Fact]
    public void DiscoveryModesAvailabilityResolutionAndConflictsWorkWithoutNativeBackend()
    {
        Assert.False(GameFunctions.Available);
        Assert.Empty(GameFunctions.All());
        Assert.Null(GameFunctions.Find("orchard:api.harvest"));
        Assert.False(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.Empty(GameFunctions.Conflicts());

        var orchard = MakeMod("orchard");
        var state = "hooked";
        var role = LibraryRole.Authority;
        string[] modes = ["after", "before", "call", "cancel", "edit", "observe", "override"];
        string[] subscribers = ["mod-a", "mod-b", "mod-a"];
        string[] overrides = ["mod-a", "mod-b"];

        Attach(orchard, () => [MakeRow(role: role, modes: modes, state: state, subscribers: subscribers, overrides: overrides)]);

        Assert.True(GameFunctions.Available);

        var info = GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(info);
        Assert.Equal("orchard:api.harvest", info.Id);
        Assert.Equal(0u, info.StableId);
        Assert.Equal("", info.Symbol);
        Assert.Equal("Orchard Api Harvest", info.DisplayName);
        Assert.Equal("", info.Capability);
        Assert.Equal(GameFunctionSide.Server, info.Side);
        Assert.Equal(GameFunctionThread.ServerTick, info.Thread);
        Assert.Equal(GameFunctionStability.Advanced, info.Stability);
        Assert.Equal(
            GameFunctionModes.Call | GameFunctionModes.Observe | GameFunctionModes.Before |
            GameFunctionModes.After | GameFunctionModes.Cancel | GameFunctionModes.Override,
            info.Modes);
        Assert.Equal(0, info.TapCount);
        Assert.Equal(GameFunctionState.Hooked, info.State);
        Assert.Equal(3, info.SubscriberCount);
        Assert.Equal(2, info.OverrideCount);
        Assert.Equal(1, info.ConflictCount);
        Assert.True(info.Resolved);

        Assert.Equal([info], GameFunctions.All());
        Assert.True(GameFunctions.IsResolved("orchard:api.harvest"));
        var communityDesc = new GameFunctionDescriptor(
            "orchard:api.harvest", 0u, "", GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, info.Modes);
        Assert.True(GameFunctions.IsResolved(communityDesc));
        Assert.Null(GameFunctions.FindBySymbol("orchard:api.harvest"));
        Assert.Null(GameFunctions.FindTap("orchard:api.harvest", "entry"));

        var conflict = Assert.Single(GameFunctions.Conflicts());
        Assert.Equal("orchard:api.harvest", conflict.FunctionId);
        Assert.Equal("Orchard Api Harvest", conflict.DisplayName);
        Assert.Equal("", conflict.Symbol);
        Assert.Equal("override", conflict.Kind);
        Assert.Equal("mod-b", conflict.Winner);
        Assert.Equal("orchard:api.harvest", conflict.WinnerLabel);
        Assert.Equal(["mod-a"], conflict.Losers);

        // Hook-only modes without call, plus client role and non-resolved states.
        modes = ["before", "observe"];
        role = LibraryRole.Client;
        state = "resolved";
        overrides = ["mod-a"];
        var hookOnly = GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(hookOnly);
        Assert.Equal(GameFunctionSide.Client, hookOnly.Side);
        Assert.Equal(GameFunctionThread.ClientMain, hookOnly.Thread);
        Assert.Equal(GameFunctionModes.Before | GameFunctionModes.Observe, hookOnly.Modes);
        Assert.Equal(GameFunctionState.Resolved, hookOnly.State);
        Assert.True(hookOnly.Resolved);
        Assert.Equal(0, hookOnly.ConflictCount);
        Assert.Empty(GameFunctions.Conflicts());

        state = "faulted";
        Assert.False(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.False(GameFunctions.IsResolved(communityDesc));
        Assert.Equal(GameFunctionState.Faulted, GameFunctions.Find("orchard:api.harvest")!.State);

        state = "unavailable";
        Assert.False(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.Equal(GameFunctionState.Unavailable, GameFunctions.Find("orchard:api.harvest")!.State);

        // Cancel without before is stripped.
        modes = ["call", "cancel"];
        Assert.Equal(GameFunctionModes.Call, GameFunctions.Find("orchard:api.harvest")!.Modes);

        // Detach removes discovery and availability cleanly.
        Detach(orchard);
        Assert.False(GameFunctions.Available);
        Assert.Empty(GameFunctions.All());
        Assert.Null(GameFunctions.Find("orchard:api.harvest"));
        Assert.False(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.Empty(GameFunctions.Conflicts());
    }

    [Fact]
    public void RawV1SubscriptionsAndTapsRefuseCommunityFunctionsWithOrWithoutNativeBackend()
    {
        var orchard = MakeMod("orchard");
        var consumer = MakeMod("consumer", advanced: true);
        Attach(orchard, () => [MakeRow(state: "resolved")]);
        Assert.NotNull(GameFunctions.Find("orchard:api.harvest"));

        // 1. Without native backend: all raw v1 subscriptions are refused.
        TestMods.As(consumer, () =>
        {
            Assert.False(GameFunctions.Observe("orchard:api.harvest", (ref GameFunctionCall _) => { }).Ok);
            Assert.False(GameFunctions.Before("orchard:api.harvest", (ref GameFunctionCall _) => { }).Ok);
            Assert.False(GameFunctions.After("orchard:api.harvest", (ref GameFunctionCall _) => { }).Ok);
            Assert.False(GameFunctions.Override("orchard:api.harvest", (ref GameFunctionCall _) => { }).Ok);
            Assert.False(GameFunctions.TapObserve("orchard:api.harvest", "entry", (ref Registers _, nuint _) => { }).Ok);
            Assert.False(GameFunctions.TapModify("orchard:api.harvest", "entry", (ref Registers _, nuint _) => { }).Ok);
        });

        // 2. With native backend present (and a real built-in function): raw v1 calls still refuse community IDs,
        //    including forged descriptors carrying a built-in StableId!
        FakeGameFunctions.Install();
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0001,
            Id = "combat.applyDamage",
            Symbol = "combat/ApplyDamage",
            DisplayName = "Apply Damage",
        });

        var zeroDesc = new GameFunctionDescriptor(
            "orchard:api.harvest", 0u, "", GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, GameFunctionModes.Before);
        var forgedDesc = new GameFunctionDescriptor(
            "orchard:api.harvest", 0x001A0001u, "combat/ApplyDamage", GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, GameFunctionModes.Before);

        TestMods.As(consumer, () =>
        {
            var r1 = GameFunctions.Before("orchard:api.harvest", (ref GameFunctionCall _) => { });
            Assert.False(r1.Ok);
            Assert.Contains("unknown function", r1.Reason ?? "", StringComparison.OrdinalIgnoreCase);

            var r2 = GameFunctions.Override(zeroDesc, (ref GameFunctionCall _) => { });
            Assert.False(r2.Ok);

            var r3 = GameFunctions.Before(forgedDesc, (ref GameFunctionCall _) => { });
            Assert.False(r3.Ok);
            Assert.Contains("unknown function", r3.Reason ?? "", StringComparison.OrdinalIgnoreCase);

            var r4 = GameFunctions.TapObserve("orchard:api.harvest", "entry", (ref Registers _, nuint _) => { });
            Assert.False(r4.Ok);
        });

        Assert.Equal(0, FakeGameFunctions.SubscribeCalls);
        Assert.Equal(0, FakeGameFunctions.SubscribeTapCalls);
    }

    [Fact]
    public void CoexistsWithNativeCatalogAndBuiltInAlwaysTakesPrecedence()
    {
        FakeGameFunctions.Install();
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0001,
            Id = "combat.applyDamage",
            Symbol = "combat/ApplyDamage",
            DisplayName = "Apply Damage",
            State = (uint)GameFunctionState.Resolved,
        });
        FakeGameFunctions.Add(new FakeGameFunctions.FuncEntry
        {
            StableId = 0x001A0002,
            Id = "orchard:native.reserved",
            Symbol = "orchard/NativeReserved",
            DisplayName = "Native Reserved",
            State = (uint)GameFunctionState.Unavailable,
        });

        var modA = MakeMod("modA", advanced: true);
        var modB = MakeMod("modB", advanced: true);
        FakeGameFunctions.SetOwnerName(GameFunctions.OwnerOf(modA), "modA");
        FakeGameFunctions.SetOwnerName(GameFunctions.OwnerOf(modB), "modB");
        TestMods.As(modA, () => Assert.True(GameFunctions.Override("combat.applyDamage", (ref GameFunctionCall c) => c.CallOriginal()).Ok));
        TestMods.As(modB, () => Assert.True(GameFunctions.Override("combat.applyDamage", (ref GameFunctionCall c) => c.CallOriginal()).Ok));

        var orchard = MakeMod("orchard");
        Attach(orchard, () =>
        [
            MakeRow(id: "orchard:api.harvest", state: "hooked", subscribers: ["c1", "c2"], overrides: ["c1", "c2"]),
            MakeRow(id: "orchard:native.reserved", state: "resolved", subscribers: ["s1", "s2"], overrides: ["s1", "s2"]),
        ]);

        var all = GameFunctions.All();
        Assert.Equal(3, all.Count);
        var builtInReserved = Assert.Single(all, f => f.Id == "orchard:native.reserved");
        Assert.Equal(0x001A0002u, builtInReserved.StableId);
        Assert.Equal(GameFunctionState.Unavailable, builtInReserved.State);

        var community = Assert.Single(all, f => f.Id == "orchard:api.harvest");
        Assert.Equal(0u, community.StableId);
        Assert.Equal("", community.Symbol);

        Assert.Equal(0x001A0002u, GameFunctions.Find("orchard:native.reserved")!.StableId);
        Assert.False(GameFunctions.IsResolved("orchard:native.reserved"));
        Assert.False(GameFunctions.IsResolved(new GameFunctionDescriptor(
            "orchard:native.reserved", 0u, "", GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, GameFunctionModes.Call)));

        // Built-in descriptor lock-free StateOf path stays untouched.
        FakeGameFunctions.StateCalls = 0;
        var builtInDesc = new GameFunctionDescriptor(
            "combat.applyDamage", 0x001A0001u, "combat/ApplyDamage", GameFunctionSide.Both,
            GameFunctionThread.Any, GameFunctionStability.Advanced, GameFunctionModes.Override);
        Assert.True(GameFunctions.IsResolved(builtInDesc));
        Assert.True(FakeGameFunctions.StateCalls > 0);

        var conflicts = GameFunctions.Conflicts();
        Assert.Equal(2, conflicts.Count);
        Assert.Contains(conflicts, c => c.FunctionId == "combat.applyDamage" && c.Winner == "modB");
        Assert.Contains(conflicts, c => c.FunctionId == "orchard:api.harvest" && c.Winner == "c2" && c.Losers.SequenceEqual(["c1"]));
        Assert.DoesNotContain(conflicts, c => c.FunctionId == "orchard:native.reserved");

        // Malformed native report JSON must still surface live community conflicts.
        FakeGameFunctions.ForceReportJson = "{truncated";
        var communityOnly = Assert.Single(GameFunctions.Conflicts());
        Assert.Equal("orchard:api.harvest", communityOnly.FunctionId);
        FakeGameFunctions.ForceReportJson = null;
    }

    [Fact]
    public void MultipleHostsAndRetirementCleanUpGameFunctionsViews()
    {
        var host1 = MakeMod("orchard");
        var host2 = MakeMod("orchard");

        Attach(host1, () => [MakeRow(state: "resolved", subscribers: ["s1"])]);
        Attach(host2, () => [MakeRow(state: "hooked", subscribers: ["s2", "s3"])]);

        var active = Assert.Single(GameFunctions.All());
        Assert.Equal(GameFunctionState.Hooked, active.State);
        Assert.Equal(2, active.SubscriberCount);

        Detach(host1);
        Assert.Equal(2, GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);

        TestMods.Retire(host2);
        Assert.False(GameFunctions.Available);
        Assert.Empty(GameFunctions.All());
        Assert.Null(GameFunctions.Find("orchard:api.harvest"));
    }

    [Fact]
    public void UnavailableAndFaultedCommunityFunctionsReportNoActiveConflictsAndTargetedLookupSkipsOthers()
    {
        var orchard = MakeMod("orchard");
        var bakery = MakeMod("bakery");
        var orchardCalls = 0;
        var bakeryCalls = 0;
        var state = "faulted";

        Attach(orchard, () =>
        {
            orchardCalls++;
            return [MakeRow(id: "orchard:api.harvest", owner: "orchard", state: state, subscribers: ["a", "b"], overrides: ["a", "b"])];
        });
        Attach(bakery, () =>
        {
            bakeryCalls++;
            return [MakeRow(id: "bakery:api.bake", owner: "bakery", state: "resolved")];
        });

        Assert.False(GameFunctions.IsResolved("combat.applyDamage"));
        Assert.Null(GameFunctions.Find("combat.applyDamage"));
        Assert.Equal(0, orchardCalls);
        Assert.Equal(0, bakeryCalls);

        var faulted = GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(faulted);
        Assert.False(faulted.Resolved);
        Assert.Equal(0, faulted.ConflictCount);
        Assert.Equal(0, bakeryCalls);
        Assert.Empty(GameFunctions.Conflicts());

        state = "unavailable";
        var unavailable = GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(unavailable);
        Assert.False(unavailable.Resolved);
        Assert.Equal(0, unavailable.ConflictCount);
        Assert.Empty(GameFunctions.Conflicts());

        bakeryCalls = 0;
        Assert.False(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.Equal(0, bakeryCalls);
    }
}
