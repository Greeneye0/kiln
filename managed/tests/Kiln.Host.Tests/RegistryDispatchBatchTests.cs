// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

// Regression tests for batched WorldLoad turns, single-mod adoption skip + epoch re-checks, multi-mod adoption read
// isolation (no WorldIr recording), and TryCommitBatchedWorld rollback / Outcome 7 (Unverified) guards.
public sealed unsafe class RegistryDispatchBatchTests : ModsFixture
{
    [RegistryEntryPoints(RegistryEntryPoint.WorldLoad)]
    private sealed class WorldOnlyAuthor(Action<RegistryContext> callback) : Mod
    {
        public override void OnRegistry(RegistryContext context) => callback(context);
    }

    private ModContext Owner(FakeRegistry native, string id)
        => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Root), native.Host.OwnerCreate(id), DataDir);

    private static void Edit(RegistryContext context, int value)
    {
        context.Capture = () => new JsonObject
        {
            ["ir"] = 1,
            ["mod"] = context.ModId,
            ["stage"] = context.Phase.ToString().ToLowerInvariant(),
            ["edits"] = new JsonArray(new JsonObject
            {
                ["registry"] = "items",
                ["select"] = "game:wood",
                ["field"] = "maxStack",
                ["op"] = value,
            }),
        }.ToJsonString();
    }

    private static int Read(RegistryContext context) =>
        int.Parse(context.ReadValue("items", "game:wood", "maxStack"), System.Globalization.CultureInfo.InvariantCulture);

    // Custom native hook state for testing TryCommitBatchedWorld non-success / Outcome 7 fallback paths without modifying FakeRegistry.
    private sealed class HookState
    {
        internal delegate* unmanaged[Cdecl]<ulong, uint, RegistryLiveReply*, nuint, ulong*, nuint, uint*, int> OrigInstall;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, RegistryLiveReply*, int> OrigRevert;
        internal uint[]? ForcedInstallOutcomes;
        internal uint ForcedRevertOutcome;
        internal int InstallCalls, RevertCalls;
    }

    private static HookState? _hook;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HookInstall(ulong ticket, uint flags, RegistryLiveReply* results, nuint resultCount, ulong* handles, nuint handleCount, uint* stale)
    {
        var h = _hook!;
        ++h.InstallCalls;
        var rc = h.OrigInstall(ticket, flags, results, resultCount, handles, handleCount, stale);
        if (rc == 0 && h.ForcedInstallOutcomes is { } outcomes)
        {
            for (nuint i = 0; i < resultCount && (int)i < outcomes.Length; ++i)
            {
                results[i].Outcome = outcomes[i];
                if (outcomes[i] == 2)
                {
                    results[i].Accepted = 0;
                    results[i].Refused = 1;
                    if (i < handleCount) handles[i] = 0;
                }
            }
        }
        return rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HookRevert(ulong owner, ulong handle, RegistryLiveReply* result)
    {
        var h = _hook!;
        ++h.RevertCalls;
        var rc = h.OrigRevert(owner, handle, result);
        if (rc == 0 && h.ForcedRevertOutcome != 0) result->Outcome = h.ForcedRevertOutcome;
        return rc;
    }

    [Fact(Timeout = 30_000)]
    public async Task MultiModWorldLoadBatchesIntoOneTurn()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            WorldConfigs.Announce(Path.Combine(DataDir, "world-batch-multi"));
            using var manager = NewManager(native.Host);
            using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
            var a = Owner(native, "mod-a");
            var b = Owner(native, "mod-b");
            dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 25); }), a, Root, false);
            dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 40); }), b, Root, false);
            dispatch.FlushLoads();
            Assert.Equal(1, native.Prepares);
            Assert.Equal(1, native.Installs);
            Assert.Equal(0, native.Submits);
            Assert.Equal(2, native.LayerCount);
            Assert.Equal(40, native.Value);
            for (var i = 0; i < 100 && Volatile.Read(ref native.ReportsBuilt) == 0; ++i) await Task.Delay(20);
            Assert.True(Volatile.Read(ref native.ReportsBuilt) > 0, "batched WorldLoad schedules off-tick report");
            a.Retire(); b.Retire();
            Assert.Equal(10, native.Value);
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task SingleModMultiPhaseWorldLoadBatchesIntoOneTurn()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            WorldConfigs.Announce(Path.Combine(DataDir, "world-batch-phases"));
            using var manager = NewManager(native.Host);
            using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
            var a = Owner(native, "mod-phases");
            dispatch.Loaded(new WorldOnlyAuthor(c =>
            {
                if (c.Phase == RegistryPhase.Add) Edit(c, 20);
                if (c.Phase == RegistryPhase.Alter) Edit(c, 35);
            }), a, Root, false);
            dispatch.FlushLoads();
            Assert.Equal(1, native.Prepares);
            Assert.Equal(1, native.Installs);
            Assert.Equal(0, native.Submits);
            Assert.Equal(2, native.LayerCount);
            Assert.Equal(35, native.Value);
            a.Retire();
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task SingleModAdoptionSkipsRecommitWhenIrAndEpochMatch()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            using var manager = NewManager(native.Host);
            using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
            var a = Owner(native, "mod-adopt-same");
            var passes = 0;
            dispatch.Loaded(new WorldOnlyAuthor(c =>
            {
                if (c.Phase != RegistryPhase.Alter) return;
                ++passes;
                Edit(c, Read(c) * 2);
            }), a, Root, false);
            // First tick: id-less WorldLoad (single call stays on classic Begin/Submit/Commit)
            dispatch.FlushLoads();
            Assert.Equal(1, passes);
            Assert.Equal(1, native.Submits);
            Assert.Equal(0, native.Installs);
            Assert.Equal(20, native.Value);
            var epochAfterIdless = native.Epoch;
            // Announce world id -> adoption pass produces identical IR at unchanged epoch -> skip revert+recommit!
            WorldConfigs.Announce(Path.Combine(DataDir, "world-adopt-same"));
            dispatch.FlushLoads();
            Assert.Equal(2, passes);
            Assert.Equal(0, native.Reverts);
            Assert.Equal(0, native.Installs);
            Assert.Equal(1, native.Submits);
            Assert.Equal(epochAfterIdless, native.Epoch);
            Assert.Equal(1, native.LayerCount);
            Assert.Equal(20, native.Value);
            a.Retire();
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task SingleModAdoptionReplacesInOneBatchedTurnWhenIrChanges()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            using var manager = NewManager(native.Host);
            using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
            var a = Owner(native, "mod-adopt-diff");
            dispatch.Loaded(new WorldOnlyAuthor(c =>
            {
                if (c.Phase != RegistryPhase.Alter) return;
                Edit(c, c.World?.Id is null ? 20 : 45);
            }), a, Root, false);
            dispatch.FlushLoads();
            Assert.Equal(20, native.Value);
            Assert.Equal(1, native.Submits);
            Assert.Equal(0, native.Installs);
            WorldConfigs.Announce(Path.Combine(DataDir, "world-adopt-diff"));
            dispatch.FlushLoads();
            Assert.Equal(1, native.Installs);
            Assert.Equal(0, native.Reverts);
            Assert.Equal(1, native.Submits);
            Assert.Equal(1, native.LayerCount);
            Assert.Equal(45, native.Value);
            a.Retire();
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task SingleModAdoptionReChecksEpochBeforeAndAfterOnRegistry()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            // Subcase 1: epoch moves BEFORE adoption OnRegistry runs -> cannot skip even with identical IR.
            using (var native = new FakeRegistry { OffTick = true })
            {
                using var manager = NewManager(native.Host);
                using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
                var a = Owner(native, "mod-epoch-before");
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 22); }), a, Root, false);
                dispatch.FlushLoads();
                Assert.Equal(0, native.Installs);
                ++native.Epoch; // external mutation before adoption
                WorldConfigs.Announce(Path.Combine(DataDir, "world-epoch-before"));
                dispatch.FlushLoads();
                Assert.Equal(1, native.Installs);
                Assert.Equal(1, native.LayerCount);
                Assert.Equal(22, native.Value);
                a.Retire();
            }
            WorldConfigs.Reset();
            // Subcase 2: epoch moves DURING adoption OnRegistry -> post-OnRegistry TryCurrentEpoch re-check prevents skip.
            using (var native = new FakeRegistry { OffTick = true })
            {
                using var manager = NewManager(native.Host);
                using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
                var a = Owner(native, "mod-epoch-during");
                var bumped = false;
                dispatch.Loaded(new WorldOnlyAuthor(c =>
                {
                    if (c.Phase != RegistryPhase.Alter) return;
                    if (c.World?.Id is not null && !bumped) { bumped = true; ++native.Epoch; }
                    Edit(c, 24);
                }), a, Root, false);
                dispatch.FlushLoads();
                Assert.Equal(0, native.Installs);
                WorldConfigs.Announce(Path.Combine(DataDir, "world-epoch-during"));
                dispatch.FlushLoads();
                Assert.True(bumped);
                Assert.Equal(1, native.Installs);
                Assert.Equal(1, native.LayerCount);
                Assert.Equal(24, native.Value);
                a.Retire();
            }
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task MultiModAdoptionRevertsPriorLayersBeforeOnRegistryAndDoesNotRecordWorldIr()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            using var manager = NewManager(native.Host);
            using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
            var a = Owner(native, "mod-multi-a");
            var b = Owner(native, "mod-multi-b");
            var bReads = new List<int>();
            dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 30); }), a, Root, false);
            dispatch.Loaded(new WorldOnlyAuthor(c =>
            {
                if (c.Phase != RegistryPhase.Alter) return;
                var seen = Read(c);
                bReads.Add(seen);
                Edit(c, seen + 5);
            }), b, Root, false);
            // Id-less pass: batched commit (Installs == 1), both read 10, neither records WorldIr (ordered.Length == 2).
            dispatch.FlushLoads();
            Assert.Equal(1, native.Installs);
            Assert.Equal(new[] { 10 }, bReads);
            Assert.Equal(15, native.Value);
            // Retire mod-b BEFORE adoption so mod-a is alone at adoption; because multi-mod Apply did not record WorldIr,
            // mod-a must NOT skip adoption (replaces via batched turn).
            b.Retire();
            WorldConfigs.Announce(Path.Combine(DataDir, "world-multi-adopt"));
            dispatch.FlushLoads();
            Assert.Equal(2, native.Installs);
            Assert.Equal(1, native.LayerCount);
            Assert.Equal(30, native.Value);
            a.Retire();
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task MultiModAdoptionIsolatesReadsAcrossMods()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            using var manager = NewManager(native.Host);
            using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
            var a = Owner(native, "mod-iso-a");
            var b = Owner(native, "mod-iso-b");
            var bReads = new List<int>();
            dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 80); }), a, Root, false);
            dispatch.Loaded(new WorldOnlyAuthor(c =>
            {
                if (c.Phase != RegistryPhase.Alter) return;
                var seen = Read(c);
                bReads.Add(seen);
                Edit(c, seen + 1);
            }), b, Root, false);
            dispatch.FlushLoads();
            Assert.Equal(new[] { 10 }, bReads);
            Assert.Equal(1, native.Installs);
            // Adoption with BOTH mods: prior WorldChanges are batch-reverted BEFORE OnRegistry runs, so b still reads 10 (not 80!).
            WorldConfigs.Announce(Path.Combine(DataDir, "world-multi-iso"));
            dispatch.FlushLoads();
            Assert.Equal(new[] { 10, 10 }, bReads);
            Assert.Equal(3, native.Installs); // 1 initial batch + 1 batch revert + 1 adoption batch
            Assert.Equal(0, native.Reverts);
            Assert.Equal(2, native.LayerCount);
            Assert.Equal(11, native.Value);
            a.Retire(); b.Retire();
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task BatchedWorldLoadFallsBackToClassicOnNonSuccessWithoutOutcome7()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            WorldConfigs.Announce(Path.Combine(DataDir, "world-fallback"));
            _hook = new HookState
            {
                OrigInstall = native.Internal->Install,
                OrigRevert = native.Live->Revert,
                ForcedInstallOutcomes = [0u, 2u], // first call retained, second refused (no Outcome 7)
            };
            native.Internal->Install = &HookInstall;
            native.Live->Revert = &HookRevert;
            try
            {
                using var manager = NewManager(native.Host);
                using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
                var a = Owner(native, "mod-fb-a");
                var b = Owner(native, "mod-fb-b");
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 50); }), a, Root, false);
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 60); }), b, Root, false);
                dispatch.FlushLoads();
                Assert.Equal(1, _hook.InstallCalls);
                Assert.Equal(1, _hook.RevertCalls); // rolled back the retained first call before classic fallback
                Assert.Equal(2, native.Submits);    // fell back to classic Begin/Submit/Commit for both calls
                Assert.Equal(2, native.LayerCount);
                Assert.Equal(60, native.Value);
                a.Retire(); b.Retire();
            }
            finally { _hook = null; }
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task BatchedWorldLoadDoesNotFallBackOnOutcome7Unverified()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            WorldConfigs.Announce(Path.Combine(DataDir, "world-unverified"));
            _hook = new HookState
            {
                OrigInstall = native.Internal->Install,
                OrigRevert = native.Live->Revert,
                ForcedInstallOutcomes = [7u, 0u], // Outcome 7 (Unverified): MUST NOT fall back to classic!
            };
            native.Internal->Install = &HookInstall;
            native.Live->Revert = &HookRevert;
            try
            {
                using var manager = NewManager(native.Host);
                using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
                var a = Owner(native, "mod-uv-a");
                var b = Owner(native, "mod-uv-b");
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 50); }), a, Root, false);
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 60); }), b, Root, false);
                dispatch.FlushLoads();
                Assert.Equal(1, _hook.InstallCalls);
                Assert.Equal(0, _hook.RevertCalls);
                Assert.Equal(0, native.Submits); // did NOT fall back to classic
                Assert.True(native.Host.Has("outcome 7"), native.Host.Dump());
                a.Retire(); b.Retire();
            }
            finally { _hook = null; }
        }
        finally { WorldConfigs.Reset(); }
    }

    [Fact(Timeout = 30_000)]
    public async Task BatchedWorldLoadStopsFallbackWhenRollbackReturnsOutcome7()
    {
        await Task.Yield();
        WorldConfigs.Reset();
        try
        {
            using var native = new FakeRegistry { OffTick = true };
            WorldConfigs.Announce(Path.Combine(DataDir, "world-rollback-uv"));
            _hook = new HookState
            {
                OrigInstall = native.Internal->Install,
                OrigRevert = native.Live->Revert,
                ForcedInstallOutcomes = [0u, 2u],
                ForcedRevertOutcome = 7u, // rollback itself returns Outcome 7 (Unverified): MUST stop classic fallback!
            };
            native.Internal->Install = &HookInstall;
            native.Live->Revert = &HookRevert;
            try
            {
                using var manager = NewManager(native.Host);
                using var dispatch = new RegistryDispatch(manager); dispatch.Prepare(100);
                var a = Owner(native, "mod-ruv-a");
                var b = Owner(native, "mod-ruv-b");
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 50); }), a, Root, false);
                dispatch.Loaded(new WorldOnlyAuthor(c => { if (c.Phase == RegistryPhase.Alter) Edit(c, 60); }), b, Root, false);
                dispatch.FlushLoads();
                Assert.Equal(1, _hook.InstallCalls);
                Assert.Equal(1, _hook.RevertCalls);
                Assert.Equal(0, native.Submits); // stopped fallback when rollback returned Outcome 7
                Assert.True(native.Host.Has("outcome 7"), native.Host.Dump());
                a.Retire(); b.Retire();
            }
            finally { _hook = null; }
        }
        finally { WorldConfigs.Reset(); }
    }
}
