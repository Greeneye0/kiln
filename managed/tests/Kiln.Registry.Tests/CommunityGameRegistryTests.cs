// SPDX-License-Identifier: MIT
#pragma warning disable KILNX035
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kiln;
using Kiln.Registry;
using Xunit;

namespace Kiln.RegistryTests;

[Collection("kiln.registry gameFunctions")]
public sealed class CommunityGameRegistryTests : IDisposable
{
    private readonly List<ModContext> _created = [];

    private sealed class FakeBackend : GameFunctionsView.IBackend
    {
        public readonly List<GameFunctionsView.EntryRaw> Entries = [];
        public string? Report;

        public int Count() => Entries.Count;

        public bool TryAt(uint index, out GameFunctionsView.EntryRaw entry)
        {
            if (index >= (uint)Entries.Count) { entry = default; return false; }
            entry = Entries[(int)index];
            return true;
        }

        public bool TryFind(string id, out GameFunctionsView.EntryRaw entry)
        {
            foreach (var e in Entries)
            {
                if (e.Id == id) { entry = e; return true; }
            }
            entry = default;
            return false;
        }

        public string? ReportJson() => Report;
    }

    public CommunityGameRegistryTests() => GameFunctionsView.Override = null;

    public void Dispose()
    {
        foreach (var mod in _created)
        {
            LibraryGameCatalog.Detach(mod);
            mod.Retire();
        }
        _created.Clear();
        GameFunctionsView.Override = null;
    }

    private ModContext MakeMod(string id, bool track = true)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "community-registry-test", id);
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", dir), 0, dir);
        if (track) _created.Add(mod);
        return mod;
    }

    private static LibraryGameRow MakeRow(
        string id = "orchard:api.harvest",
        string owner = "orchard",
        string version = "1.0.0",
        LibraryRole role = LibraryRole.Authority,
        string[]? modes = null,
        string state = "resolved",
        string[]? subscribers = null,
        string[]? overrides = null) =>
        new(
            id,
            owner,
            version,
            role,
            modes ?? ["after", "before", "call", "cancel", "edit", "observe", "override"],
            state,
            subscribers ?? [],
            overrides ?? []);

    [Fact]
    public void BridgeContractMatchesExactSignaturesAndGuardsNullArguments()
    {
        var rowType = typeof(LibraryGameRow);
        Assert.True(rowType.IsSealed);
        Assert.Equal("Kiln", rowType.Namespace);

        var catalogType = typeof(LibraryGameCatalog);
        Assert.Equal("Kiln", catalogType.Namespace);
        Assert.True(catalogType.IsAbstract && catalogType.IsSealed);

        var mod = MakeMod("orchard");
        Assert.Throws<ArgumentNullException>(() => LibraryGameCatalog.Attach(null!, () => []));
        Assert.Throws<ArgumentNullException>(() => LibraryGameCatalog.Attach(mod, null!));
        Assert.Throws<ArgumentNullException>(() => LibraryGameCatalog.Detach(null!));
    }

    [Fact]
    public void SurfacesCommunityFunctionsLiveUpdatesConflictsAndRemovalWithoutNativeBackend()
    {
        Assert.False(Registries.GameFunctions.Available);
        Assert.Empty(Registries.GameFunctions.All());
        Assert.Null(Registries.GameFunctions.Find("orchard:api.harvest"));
        Assert.Empty(Registries.GameFunctions.Conflicts());

        var orchard = MakeMod("orchard");
        var state = "resolved";
        var role = LibraryRole.Authority;
        string[] subscribers = [];
        string[] overrides = [];

        LibraryGameCatalog.Attach(orchard, () => [MakeRow(role: role, state: state, subscribers: subscribers, overrides: overrides)]);

        Assert.True(Registries.GameFunctions.Available);

        var initial = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(initial);
        Assert.Equal("orchard:api.harvest", initial.Id);
        Assert.Equal("Orchard Api Harvest", initial.DisplayName);
        Assert.Equal("community", initial.Stability);
        Assert.Equal("server", initial.Side);
        Assert.Equal("resolved", initial.State);
        Assert.Equal("", initial.Capability);
        Assert.Equal(0, initial.SubscriberCount);
        Assert.Equal(0, initial.OverrideCount);
        Assert.Equal(0, initial.ConflictCount);
        Assert.True(initial.Available);
        Assert.Equal([initial], Registries.GameFunctions.All());
        Assert.Null(Registries.GameFunctions.Find("orchard:api.missing"));
        Assert.Empty(Registries.GameFunctions.Conflicts());

        // Live hooks including repeating subscriber IDs and a single override (no conflict yet).
        state = "hooked";
        subscribers = ["harvester", "harvester", "picker"];
        overrides = ["harvester"];

        var hooked = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(hooked);
        Assert.Equal("hooked", hooked.State);
        Assert.Equal(3, hooked.SubscriberCount);
        Assert.Equal(1, hooked.OverrideCount);
        Assert.Equal(0, hooked.ConflictCount);
        Assert.True(hooked.Available);
        Assert.Empty(Registries.GameFunctions.Conflicts());

        // Second override introduces an override conflict; winner is last in registration order.
        subscribers = ["harvester", "harvester", "picker", "baskets"];
        overrides = ["harvester", "picker", "baskets"];

        var conflicted = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(conflicted);
        Assert.Equal(4, conflicted.SubscriberCount);
        Assert.Equal(3, conflicted.OverrideCount);
        Assert.Equal(1, conflicted.ConflictCount);

        var conflict = Assert.Single(Registries.GameFunctions.Conflicts());
        Assert.Equal("orchard:api.harvest", conflict.FunctionId);
        Assert.Equal("Orchard Api Harvest", conflict.DisplayName);
        Assert.Equal("baskets", conflict.Winner);
        Assert.Equal(["harvester", "picker"], conflict.Losers);
        Assert.Contains("Orchard Api Harvest", conflict.Summary);
        Assert.Contains("baskets", conflict.Summary);
        Assert.Contains("harvester, picker", conflict.Summary);

        // Faulted and unavailable states mark the function unavailable while keeping it visible.
        state = "faulted";
        var faulted = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(faulted);
        Assert.Equal("faulted", faulted.State);
        Assert.False(faulted.Available);

        state = "unavailable";
        role = LibraryRole.Client;
        var unavailable = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(unavailable);
        Assert.Equal("client", unavailable.Side);
        Assert.Equal("unavailable", unavailable.State);
        Assert.False(unavailable.Available);

        // Detach removes the provider from all registry views.
        LibraryGameCatalog.Detach(orchard);
        Assert.False(Registries.GameFunctions.Available);
        Assert.Empty(Registries.GameFunctions.All());
        Assert.Null(Registries.GameFunctions.Find("orchard:api.harvest"));
        Assert.Empty(Registries.GameFunctions.Conflicts());
    }

    [Fact]
    public void UnifiedNativeBackendSurfacesDynamicCommunityEntriesWithoutMergingSideCatalog()
    {
        var fake = new FakeBackend();
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "engine.internalLoop", "Internal Loop", Stability: 1, Side: 3, State: 2,
            Capability: "", SubscriberCount: 1, OverrideCount: 0, ConflictCount: 0));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "orchard:secret.internal", "Orchard Internal", Stability: 1, Side: 1, State: 2,
            Capability: "", SubscriberCount: 1, OverrideCount: 0, ConflictCount: 0));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "combat.applyDamage", "Apply Damage", Stability: 3, Side: 1, State: 2,
            Capability: "combat.damage", SubscriberCount: 2, OverrideCount: 2, ConflictCount: 1));
        fake.Entries.Add(new GameFunctionsView.EntryRaw(
            "orchard:api.harvest", "Orchard Api Harvest", Stability: 3, Side: 1, State: 2,
            Capability: "", SubscriberCount: 2, OverrideCount: 2, ConflictCount: 1, Flags: 1u));
        fake.Report = JsonSerializer.Serialize(new
        {
            format = 1,
            conflicts = new object[]
            {
                new
                {
                    function = "combat.applyDamage",
                    displayName = "Apply Damage",
                    winner = "mod:beta",
                    losers = new[] { new { owner = "mod:alpha", label = "0xDEADBEEF" } },
                },
                new
                {
                    function = "orchard:api.harvest",
                    displayName = "Orchard Api Harvest",
                    stability = "community",
                    winner = "mod:b",
                    losers = new[] { new { owner = "mod:a", label = "orchard:api.harvest" } },
                },
            },
        });
        GameFunctionsView.Override = fake;

        // Side catalog entries must NOT be merged or double-counted while a native backend is live.
        var orchard = MakeMod("orchard");
        LibraryGameCatalog.Attach(orchard, () =>
        [
            MakeRow(id: "orchard:api.harvest", state: "hooked", subscribers: ["a", "b"], overrides: ["a", "b"]),
            MakeRow(id: "orchard:only.sidecatalog", state: "resolved", subscribers: ["x", "y"], overrides: ["x", "y"]),
        ]);

        var all = Registries.GameFunctions.All();
        Assert.Equal(2, all.Count);
        Assert.Contains(all, f => f.Id == "combat.applyDamage" && f.Stability == "advanced");
        Assert.Contains(all, f => f.Id == "orchard:api.harvest" && f.Stability == "community");
        Assert.DoesNotContain(all, f => f.Id == "engine.internalLoop");
        Assert.DoesNotContain(all, f => f.Id == "orchard:secret.internal");
        Assert.DoesNotContain(all, f => f.Id == "orchard:only.sidecatalog");

        Assert.Null(Registries.GameFunctions.Find("engine.internalLoop"));
        Assert.Null(Registries.GameFunctions.Find("orchard:secret.internal"));
        Assert.Null(Registries.GameFunctions.Find("orchard:only.sidecatalog"));
        Assert.Equal("Apply Damage", Registries.GameFunctions.Find("combat.applyDamage")!.DisplayName);
        var comm = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(comm);
        Assert.Equal("community", comm.Stability);
        Assert.Equal("Orchard Api Harvest", comm.DisplayName);

        var conflicts = Registries.GameFunctions.Conflicts();
        Assert.Equal(2, conflicts.Count);
        Assert.Contains(conflicts, c => c.FunctionId == "combat.applyDamage" && c.Winner == "mod:beta");
        Assert.Contains(conflicts, c => c.FunctionId == "orchard:api.harvest" && c.Winner == "mod:b" && c.Losers.SequenceEqual(["mod:a"]));
        Assert.DoesNotContain(conflicts, c => c.FunctionId == "orchard:only.sidecatalog");

        // Malformed native JSON returns empty cleanly without merging the side catalog.
        fake.Report = "{not-valid-json";
        Assert.Empty(Registries.GameFunctions.Conflicts());
    }

    [Fact]
    public void BeginUnloadAndRetireAutomaticallyDetachAndRejectLateAttach()
    {
        var orchard = MakeMod("orchard");
        LibraryGameCatalog.Attach(orchard, () => [MakeRow()]);
        Assert.Single(LibraryGameCatalog.Snapshot());

        // BeginUnload stops publication immediately and does not block unload.
        Assert.Null(orchard.BeginUnload());
        Assert.Empty(LibraryGameCatalog.Snapshot());
        Assert.False(Registries.GameFunctions.Available);

        // Late attach on an unloading context is ignored.
        LibraryGameCatalog.Attach(orchard, () => [MakeRow()]);
        Assert.Empty(LibraryGameCatalog.Snapshot());

        var bakery = MakeMod("bakery");
        LibraryGameCatalog.Attach(bakery, () => [MakeRow(id: "bakery:api.bake", owner: "bakery")]);
        Assert.Single(LibraryGameCatalog.Snapshot());

        // Direct Retire also removes the provider.
        bakery.Retire();
        Assert.Empty(LibraryGameCatalog.Snapshot());

        LibraryGameCatalog.Attach(bakery, () => [MakeRow(id: "bakery:api.bake", owner: "bakery")]);
        Assert.Empty(LibraryGameCatalog.Snapshot());
    }

    [Fact]
    public void WeakOwnershipCollectsAbandonedProviderAndCapturingClosure()
    {
        var weak = AttachAbandonedProvider();

        for (var i = 0; i < 6 && weak.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(weak.IsAlive);
        Assert.Empty(LibraryGameCatalog.Snapshot());
        Assert.False(Registries.GameFunctions.Available);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference AttachAbandonedProvider()
    {
        var mod = MakeMod("ephemeral", track: false);
        // Deliberately capture `mod` in the snapshot closure to prove ephemeron collection works.
        LibraryGameCatalog.Attach(mod, () =>
            [MakeRow(id: $"{mod.Info.Id}:api.temp", owner: mod.Info.Id, state: "resolved")]);
        Assert.Single(LibraryGameCatalog.Snapshot());
        return new WeakReference(mod);
    }

    [Fact]
    public void MultipleTestHostsAndDuplicateIdsAreIsolatedDeduplicatedAndDeterministic()
    {
        var host1 = MakeMod("orchard");
        var host2 = MakeMod("orchard");

        LibraryGameCatalog.Attach(host1, () =>
        [
            MakeRow(id: "orchard:api.harvest", version: "1.0.0", state: "resolved", subscribers: ["s1"]),
            MakeRow(id: "orchard:api.harvest", version: "1.0.1", state: "resolved", subscribers: ["s1", "s2"]),
        ]);

        var singleHost = Assert.Single(LibraryGameCatalog.Snapshot());
        Assert.Equal("1.0.1", singleHost.Version);
        Assert.Equal(2, singleHost.Subscribers.Length);

        // Second test host attaches another ModContext with the same provider ID.
        LibraryGameCatalog.Attach(host2, () =>
            [MakeRow(id: "orchard:api.harvest", version: "2.0.0", state: "hooked", subscribers: ["h2"])]);

        var bothHosts = Assert.Single(LibraryGameCatalog.Snapshot());
        Assert.Equal("2.0.0", bothHosts.Version);
        Assert.Equal("hooked", bothHosts.State);
        Assert.Equal(1, Registries.GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);

        // Detaching host1 does NOT remove host2's live attachment.
        LibraryGameCatalog.Detach(host1);
        var onlyHost2 = Assert.Single(LibraryGameCatalog.Snapshot());
        Assert.Equal("2.0.0", onlyHost2.Version);

        // Re-attaching host1 makes host1 newer; detaching host1 falls back cleanly to host2.
        LibraryGameCatalog.Attach(host1, () =>
            [MakeRow(id: "orchard:api.harvest", version: "3.0.0", state: "resolved", subscribers: ["h1a", "h1b", "h1c"])]);
        Assert.Equal("3.0.0", Assert.Single(LibraryGameCatalog.Snapshot()).Version);

        LibraryGameCatalog.Detach(host1);
        Assert.Equal("2.0.0", Assert.Single(LibraryGameCatalog.Snapshot()).Version);

        LibraryGameCatalog.Detach(host2);
        Assert.Empty(LibraryGameCatalog.Snapshot());
    }

    [Fact]
    public void SanitizationRejectsSpoofingAndInvalidModesAndCopiesArraysDefensively()
    {
        var orchard = MakeMod("orchard");
        var reserved = MakeMod("kiln");
        var throwing = MakeMod("broken");

        var backingModes = new[] { "override", "cancel", "call", "bogus", "call", "before", "edit" };
        var backingSubs = new[] { "sub-a", "", "  ", "sub-a" };
        var backingOverrides = new[] { "ov-1", "ov-2" };

        LibraryGameCatalog.Attach(reserved, () => [MakeRow(id: "kiln:api.spoof", owner: "kiln")]);
        LibraryGameCatalog.Attach(throwing, () => throw new InvalidOperationException("boom"));
        LibraryGameCatalog.Attach(orchard, () =>
        [
            MakeRow(id: "combat.applyDamage", owner: "orchard"),
            MakeRow(id: "bakery:api.bake", owner: "bakery"),
            MakeRow(id: "orchard:api.noBefore", modes: ["call", "cancel", "edit"], state: "weird"),
            new LibraryGameRow("orchard:api.harvest", "orchard", "1.2.3", LibraryRole.Authority, backingModes, "Hooked", backingSubs, backingOverrides),
        ]);

        var snap = LibraryGameCatalog.Snapshot();
        Assert.Equal(2, snap.Length);
        Assert.Equal("orchard:api.harvest", snap[0].Id);
        Assert.Equal("orchard:api.noBefore", snap[1].Id);

        Assert.Equal(["before", "call", "cancel", "edit", "override"], snap[0].Modes);
        Assert.Equal("hooked", snap[0].State);
        Assert.Equal(["sub-a", "sub-a"], snap[0].Subscribers);
        Assert.Equal(["ov-1", "ov-2"], snap[0].Overrides);

        // cancel/edit without before are dropped; unrecognized state becomes unavailable.
        Assert.Equal(["call"], snap[1].Modes);
        Assert.Equal("unavailable", snap[1].State);

        // Mutating snapshot arrays or host backing arrays must not corrupt future/past snapshots.
        snap[0].Modes[0] = "corrupted";
        snap[0].Subscribers[0] = "corrupted";
        backingOverrides[0] = "mutated-host";
        var snap2 = LibraryGameCatalog.Snapshot();
        Assert.Equal(["before", "call", "cancel", "edit", "override"], snap2[0].Modes);
        Assert.Equal(["sub-a", "sub-a"], snap2[0].Subscribers);
        Assert.Equal(["mutated-host", "ov-2"], snap2[0].Overrides);

        // Serialized registry records never leak addresses, RVAs, or sigdb symbols.
        var json = JsonSerializer.Serialize(new
        {
            all = Registries.GameFunctions.All(),
            conflicts = Registries.GameFunctions.Conflicts(),
        });
        Assert.DoesNotContain("0x", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Symbol", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Rva", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SnapshotReleasesLockBeforeCallbackAndHandlesConcurrentAttachDetachSafely()
    {
        var reentrant = MakeMod("reentrant");
        var helper = MakeMod("helper");
        LibraryGameCatalog.Attach(reentrant, () =>
        {
            // Re-entrant Attach/Detach from inside Snapshot callback must not deadlock.
            LibraryGameCatalog.Attach(helper, () => [MakeRow(id: "helper:api.ping", owner: "helper")]);
            LibraryGameCatalog.Detach(helper);
            return [MakeRow(id: "reentrant:api.ok", owner: "reentrant")];
        });

        var row = Assert.Single(LibraryGameCatalog.Snapshot());
        Assert.Equal("reentrant:api.ok", row.Id);
        LibraryGameCatalog.Detach(reentrant);

        // Concurrent readers and writers across threads.
        var workers = new ModContext[4];
        for (var i = 0; i < workers.Length; i++) workers[i] = MakeMod($"worker{i}");

        var testCt = TestContext.Current.CancellationToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(testCt);
        cts.CancelAfter(TimeSpan.FromMilliseconds(350));
        var tasks = new List<Task>();
        for (var i = 0; i < workers.Length; i++)
        {
            var idx = i;
            var mod = workers[idx];
            tasks.Add(Task.Run(() =>
            {
                var n = 0;
                while (!cts.IsCancellationRequested)
                {
                    var count = ++n;
                    LibraryGameCatalog.Attach(mod, () =>
                        [MakeRow(id: $"{mod.Info.Id}:api.step", owner: mod.Info.Id, state: (count & 1) == 0 ? "hooked" : "resolved",
                            subscribers: ["c1", "c2"], overrides: (count & 1) == 0 ? ["c1", "c2"] : ["c1"])]);
                    if ((count & 3) == 0) LibraryGameCatalog.Detach(mod);
                }
            }, testCt));
        }
        for (var r = 0; r < 2; r++)
        {
            tasks.Add(Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var all = Registries.GameFunctions.All();
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var s in all) Assert.True(ids.Add(s.Id));
                    _ = Registries.GameFunctions.Conflicts();
                    _ = Registries.GameFunctions.Find("worker0:api.step");
                }
            }, testCt));
        }

        await Task.WhenAll(tasks);
    }

    [Fact]
    public void UnavailableAndFaultedCommunityFunctionsReportNoActiveConflicts()
    {
        var orchard = MakeMod("orchard");
        var state = "faulted";
        LibraryGameCatalog.Attach(orchard, () =>
            [MakeRow(state: state, subscribers: ["a", "b"], overrides: ["a", "b"])]);

        var faulted = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(faulted);
        Assert.False(faulted.Available);
        Assert.Equal(0, faulted.ConflictCount);
        Assert.Empty(Registries.GameFunctions.Conflicts());

        state = "unavailable";
        var unavailable = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(unavailable);
        Assert.False(unavailable.Available);
        Assert.Equal(0, unavailable.ConflictCount);
        Assert.Empty(Registries.GameFunctions.Conflicts());
    }

    [Fact]
    public void FindSkipsNonCommunityIdsAndUnrelatedProviders()
    {
        var orchard = MakeMod("orchard");
        var bakery = MakeMod("bakery");
        var orchardCalls = 0;
        var bakeryCalls = 0;

        LibraryGameCatalog.Attach(orchard, () =>
        {
            orchardCalls++;
            return [MakeRow(id: "orchard:api.harvest", owner: "orchard")];
        });
        LibraryGameCatalog.Attach(bakery, () =>
        {
            bakeryCalls++;
            return [MakeRow(id: "bakery:api.bake", owner: "bakery")];
        });

        Assert.Null(Registries.GameFunctions.Find("combat.applyDamage"));
        Assert.Equal(0, orchardCalls);
        Assert.Equal(0, bakeryCalls);

        Assert.NotNull(Registries.GameFunctions.Find("orchard:api.harvest"));
        Assert.Equal(1, orchardCalls);
        Assert.Equal(0, bakeryCalls);

        Assert.NotNull(Registries.GameFunctions.Find("bakery:api.bake"));
        Assert.Equal(1, orchardCalls);
        Assert.Equal(1, bakeryCalls);
    }
}
