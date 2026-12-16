// SPDX-License-Identifier: MIT
#if KILN_UNIFIED_GF_FIXTURE
#pragma warning disable KILNX031, KILNX035
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln.Hooks.Tests;
using Kiln.Registry;
using TestHookTable = Kiln.Hooks.Tests.FakeRegistry;
using Xunit;

namespace Kiln.Host.Tests;

[CollectionDefinition("kiln.unified.gf", DisableParallelization = true)]
public sealed class UnifiedGfCollection;

[Collection("kiln.unified.gf")]
public sealed unsafe class UnifiedGameFunctionRegistryTests : ModsFixture
{
    private const string Fixture = "kiln_unified_gf_fixture";

    private static class Native
    {
        [DllImport(Fixture)] internal static extern nint unified_make(uint side);
        [DllImport(Fixture)] internal static extern void unified_drop(nint host);
        [DllImport(Fixture)] internal static extern nint unified_gf_table(nint host);
        [DllImport(Fixture)] internal static extern nint unified_host_table(nint host);
        [DllImport(Fixture)] internal static extern void unified_set_owner(nint host, ulong owner,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int alive, int advanced, int managedHost);
        [DllImport(Fixture)] internal static extern uint unified_revoke_owner(nint host, ulong owner);
        [DllImport(Fixture)] internal static extern void unified_set_on_thread(nint host, int onTick);
        [DllImport(Fixture)] internal static extern void unified_set_collision(nint host,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? idA,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? idB, uint forcedSid);
        [DllImport(Fixture)] internal static extern uint unified_fault_reports(nint host);
        [DllImport(Fixture)] internal static extern uint unified_builtin_originals(nint host);
        [DllImport(Fixture)] internal static extern uint unified_derive_id([MarshalAs(UnmanagedType.LPUTF8Str)] string id);

        [DllImport(Fixture)] internal static extern int unified_native_sub_before(nint host, ulong owner, uint funcId,
            int prio, [MarshalAs(UnmanagedType.LPUTF8Str)] string label, long addArg0, long addStack4,
            int doCancel, ulong cancelRet, int throwCpp, int setNanF32Arg1, float addF32Arg1,
            uint reenterFuncId, int* outCalls, int* outDisabled, int* outNestedRc,
            delegate* unmanaged[Cdecl]<void*, void> cb, void* cbCtx, ulong* outHandle);

        [DllImport(Fixture)] internal static extern int unified_native_sub_override(nint host, ulong owner, uint funcId,
            int prio, [MarshalAs(UnmanagedType.LPUTF8Str)] string label, long arg0Add, long retAdd,
            int callOrigTimes, int useCustomRet, ulong customRet, int throwBeforeOrig, int throwAfterOrig,
            int* outCalls, int* outOrigRc1, int* outOrigRc2, int* outDisabled,
            delegate* unmanaged[Cdecl]<void*, void> cb, void* cbCtx, ulong* outHandle);

        [DllImport(Fixture)] internal static extern int unified_native_sub_after(nint host, ulong owner, uint funcId,
            int prio, [MarshalAs(UnmanagedType.LPUTF8Str)] string label, int tryMutateRet, ulong mutateRetVal,
            int* outCalls, uint* outLastFlags, ulong* outLastRet, int* outDisabled,
            delegate* unmanaged[Cdecl]<void*, void> cb, void* cbCtx, ulong* outHandle);

        [DllImport(Fixture)] internal static extern int unified_native_sub_observe(nint host, ulong owner, uint funcId,
            int prio, [MarshalAs(UnmanagedType.LPUTF8Str)] string label, uint nestedCallFuncId,
            int* outCalls, uint* outLastFlags, ulong* outLastRet, int* outNestedRc,
            delegate* unmanaged[Cdecl]<void*, void> cb, void* cbCtx, ulong* outHandle);

        [DllImport(Fixture)] internal static extern int unified_native_unsubscribe(nint host, ulong handle);

        [DllImport(Fixture)] internal static extern int unified_native_call(nint host, ulong callerOwner, uint funcId,
            ulong gpr0, ulong gpr1, ulong gpr2, ulong gpr3, float f0, float f1, double d2,
            ulong s4, ulong s5, ulong s6, int hasStack, ulong* outRax, float* outF0r, double* outD0r);

        [DllImport(Fixture)] internal static extern int unified_native_call_ex(nint host, ulong callerOwner, uint funcId,
            ulong gpr0, uint flags, ulong* outRax);

        [DllImport(Fixture)] internal static extern int unified_native_prepare_call(nint host, ulong callerOwner, uint funcId,
            uint flags, nuint* outTarget);

        [DllImport(Fixture)] internal static extern nuint unified_native_address(nint host, uint funcId);
        [DllImport(Fixture)] internal static extern int unified_native_set_fake(nint host, uint funcId);
        [DllImport(Fixture)] internal static extern int unified_native_invoke_hook_for_test(nint host, uint funcId);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TrampolineAction(void* ctx)
    {
        if (ctx == null) return;
        if (GCHandle.FromIntPtr((nint)ctx).Target is Action action) action();
    }

    private sealed class UnifiedRig : LibraryGameDispatchHarness
    {
        internal readonly nint NativeHost;
        internal readonly NativeLibraryGameRegistry Registry;

        private UnifiedRig(nint nativeHost, NativeLibraryGameRegistry registry) : base(registry)
        {
            NativeHost = nativeHost;
            Registry = registry;
            OnOwnerCreated = (owner, id) =>
                Native.unified_set_owner(NativeHost, owner, "mod:" + id, alive: 1, advanced: 1, managedHost: 1);
            Runtime.GameSession = (_, _) => true;
            Runtime.BeginTick(LibraryRole.Authority);
        }

        internal static UnifiedRig Create(uint side = KilnAbi.SideServer)
        {
            var host = Native.unified_make(side);
            try
            {
                var gfTable = Native.unified_gf_table(host);
                var hostTable = (NativeLibraryGameRegistry.HostTable*)Native.unified_host_table(host);
                var registry = NativeLibraryGameRegistry.FromTable(hostTable)
                    ?? throw new InvalidOperationException("NativeLibraryGameRegistry.FromTable returned null.");
                GameFunctionsNative.UseForTests((GameFunctionsNative.Table*)gfTable);
                GameFunctionsView.UseNativeForTests((GameFunctionsView.NativeTable*)gfTable);
                return new UnifiedRig(host, registry);
            }
            catch
            {
                GameFunctionsNative.UseForTests(null);
                GameFunctionsView.UseNativeForTests(null);
                Native.unified_drop(host);
                throw;
            }
        }

        internal ModContext RunAs(LibraryRuntime.Participant p, Action action)
        {
            var prev = ModContext.CurrentMod;
            ModContext.CurrentMod = p.Mod.ModContext;
            try
            {
                action();
                return p.Mod.ModContext;
            }
            finally
            {
                ModContext.CurrentMod = prev;
            }
        }

        public override void Dispose()
        {
            base.Dispose();
            Registry.Dispose();
            GameFunctionsNative.UseForTests(null);
            GameFunctionsView.UseNativeForTests(null);
            Native.unified_drop(NativeHost);
        }
    }

    [Fact]
    public void SingleRegistryZeroDoubleEnumerationDeterministicIdsAndLongIdPrefixGuard()
    {
        using var rig = UnifiedRig.Create();

        var prefix95 = new string('p', 87); // "longmod:" (8) + 87 = 95 bytes before suffix
        var longNameA = prefix95 + ".alpha"; // total 101 bytes (> 95)
        var longNameB = prefix95 + ".beta";  // identical 95-byte prefix, total 100 bytes (> 95)
        var longIdA = "longmod:" + longNameA;
        var longIdB = "longmod:" + longNameB;
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(longIdA) > 95);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(longIdB) > 95);

        rig.Plan(
            LibraryGameDispatchHarness.GamePackage("orchard", provides: [new("api.harvest")]),
            LibraryGameDispatchHarness.GamePackage("longmod", provides: [new(longNameA), new(longNameB)]));

        var harvestKey = rig.GameKey<uint, uint>("orchard:api.harvest");
        var longKeyA = rig.GameKey<uint, uint>(longIdA);
        var longKeyB = rig.GameKey<uint, uint>(longIdB);

        rig.Stage("orchard", api => api.Define(harvestKey, x => LibraryAnswer<uint>.Accept(x + 1)), advanced: true);
        rig.Stage("longmod", api =>
        {
            api.Define(longKeyA, x => LibraryAnswer<uint>.Accept(x + 10));
            api.Define(longKeyB, x => LibraryAnswer<uint>.Accept(x + 20));
        }, advanced: true);
        rig.Publish();

        // Side catalog stays completely empty when native registry is active (zero double-counting / UI duplication).
        Assert.Empty(LibraryGameCatalog.Snapshot());

        // Single registry counts match exactly across native core, Kiln.Hooks.GameFunctions, and Kiln.Registry.
        var gfTable = (GameFunctionsNative.Table*)Native.unified_gf_table(rig.NativeHost);
        var nativeCount = (int)gfTable->Count();
        var hooksAll = GameFunctions.All();
        var regAll = Registries.GameFunctions.All();
        Assert.Equal(4, nativeCount); // 1 built-in + 3 dynamic
        Assert.Equal(nativeCount, hooksAll.Count);
        Assert.Equal(nativeCount, regAll.Count);

        // Built-in entry remains untouched with locked ID, symbol, and "advanced" stability.
        var builtIn = Assert.Single(hooksAll, f => f.Id == "combat.applyDamage");
        Assert.Equal(0x00360001u, builtIn.StableId);
        Assert.Equal("combat/ApplyDamage", builtIn.Symbol);
        Assert.Equal("advanced", Registries.GameFunctions.Find("combat.applyDamage")!.Stability);

        // Community entry has identical deterministic nonzero StableId in C++, C# catalog, and GameFunctions.
        var expectedSid = Native.unified_derive_id("orchard:api.harvest");
        Assert.Equal(expectedSid, LibraryGameCatalog.DeriveStableId("orchard:api.harvest"));
        Assert.InRange(expectedSid, LibraryGameCatalog.DynamicIdMin, LibraryGameCatalog.DynamicIdMax);

        var harvestHooks = GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(harvestHooks);
        Assert.Equal(expectedSid, harvestHooks.StableId);
        Assert.Equal("", harvestHooks.Symbol);
        Assert.Equal(GameFunctionStability.Advanced, harvestHooks.Stability);
        Assert.Equal(GameFunctionState.Resolved, harvestHooks.State);
        Assert.True(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.True(GameFunctions.IsResolved(new GameFunctionDescriptor(
            "orchard:api.harvest", expectedSid, "", GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, harvestHooks.Modes)));

        var harvestReg = Registries.GameFunctions.Find("orchard:api.harvest");
        Assert.NotNull(harvestReg);
        Assert.Equal("community", harvestReg.Stability);
        Assert.Equal("resolved", harvestReg.State);
        Assert.True(harvestReg.Available);

        // Long IDs (>95B): v1 InfoRaw omits inline id (sets InfoIdOmitted, id[0]==0, never truncated),
        // while GameFunctions, Registries.GameFunctions, and report_json return exact untruncated IDs.
        var sidA = LibraryGameCatalog.DeriveStableId(longIdA);
        var sidB = LibraryGameCatalog.DeriveStableId(longIdB);
        Assert.NotEqual(sidA, sidB);
        Assert.True(GameFunctionsNative.TryInfo(sidA, out var rawA));
        Assert.NotEqual(0u, rawA.Flags & GameFunctionsNative.InfoDynamic);
        Assert.NotEqual(0u, rawA.Flags & GameFunctionsNative.InfoIdOmitted);
        Assert.Equal((byte)0, rawA.Id[0]);

        Assert.Equal(longIdA, GameFunctions.Find(longIdA)!.Id);
        Assert.Equal(longIdB, GameFunctions.Find(longIdB)!.Id);
        Assert.Equal(longIdA, Registries.GameFunctions.Find(longIdA)!.Id);
        Assert.Equal(longIdB, Registries.GameFunctions.Find(longIdB)!.Id);
        Assert.Contains(hooksAll, f => f.Id == longIdA && f.StableId == sidA);
        Assert.Contains(hooksAll, f => f.Id == longIdB && f.StableId == sidB);
        Assert.Contains(regAll, f => f.Id == longIdA && f.Stability == "community");
        Assert.Contains(regAll, f => f.Id == longIdB && f.Stability == "community");

        // Report JSON includes full untruncated IDs and "community" stability.
        var json = GameFunctionsNative.ReadReportJson();
        Assert.NotNull(json);
        using var doc = JsonDocument.Parse(json);
        var funcs = doc.RootElement.GetProperty("functions").EnumerateArray().ToArray();
        Assert.Contains(funcs, e => e.GetProperty("id").GetString() == longIdA && e.GetProperty("stability").GetString() == "community");
        Assert.Contains(funcs, e => e.GetProperty("id").GetString() == longIdB && e.GetProperty("stability").GetString() == "community");

        // Prefix/StableId spoofing guard: descriptor pairing sidA with longIdB subscribes to longIdB, NOT longIdA!
        var orchard = rig.Owner("orchard");
        var spoofedDesc = new GameFunctionDescriptor(
            longIdB, sidA, "", GameFunctionSide.Server, GameFunctionThread.ServerTick,
            GameFunctionStability.Advanced, GameFunctionModes.Observe);
        var subBCount = 0;
        rig.RunAs(orchard, () =>
        {
            var r = GameFunctions.Observe(spoofedDesc, (ref GameFunctionCall _) => subBCount++);
            Assert.True(r.Ok, r.Reason);
        });
        ulong outRax = 0;
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sidA, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &outRax, null, null));
        Assert.Equal(15UL, outRax);
        Assert.Equal(0, subBCount);
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sidB, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &outRax, null, null));
        Assert.Equal(25UL, outRax);
        Assert.Equal(1, subBCount);
    }

    [Fact]
    public void MixedTypedNativeCppAndManagedGameFunctionsShareOneInterleavedPlanInBothDirections()
    {
        using var rig = UnifiedRig.Create();

        var trace = new List<string>();
        var originals = 0;

        rig.Plan(
            LibraryGameDispatchHarness.GamePackage("orchard", provides: [new("api.harvest")]),
            LibraryGameDispatchHarness.GamePackage("typed_hi", uses: [new("orchard", "api.harvest")]),
            LibraryGameDispatchHarness.GamePackage("typed_lo", uses: [new("orchard", "api.harvest")]),
            LibraryGameDispatchHarness.GamePackage("gf_mod", uses: [new("orchard", "api.harvest")]));

        var key = rig.GameKey<uint, uint>("orchard:api.harvest");
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> typedCall = default;

        rig.Stage("orchard", api => source = api.Define(key, req =>
        {
            originals++;
            trace.Add($"orig({req})");
            return LibraryAnswer<uint>.Accept(req * 10u);
        }), advanced: true);

        rig.Stage("typed_hi", api =>
        {
            typedCall = api.Bind(key);
            api.Before(key, req => { trace.Add($"typed-before-20({req})"); return LibraryGameChange<uint, uint>.Edit(req + 1u); }, priority: 20);
            api.After(key, (req, rep) => trace.Add($"typed-after-20({req}->{rep})"), priority: 20);
            api.Observe(key, (req, rep) => trace.Add($"typed-obs-20({req}->{rep})"), priority: 20);
        }, advanced: true);

        rig.Stage("typed_lo", api =>
        {
            api.Before(key, req => { trace.Add($"typed-before-5({req})"); return LibraryGameChange<uint, uint>.Edit(req + 2u); }, priority: 5);
            api.After(key, (req, rep) => trace.Add($"typed-after-5({req}->{rep})"), priority: 5);
            api.Observe(key, (req, rep) => trace.Add($"typed-obs-5({req}->{rep})"), priority: 5);
        }, advanced: true);

        var gfMod = rig.Stage("gf_mod", _ => { }, advanced: true);
        rig.Publish();

        var sid = LibraryGameCatalog.DeriveStableId("orchard:api.harvest");
        const ulong cppOwner = 9001;
        Native.unified_set_owner(rig.NativeHost, cppOwner, "native:cpp-mod", alive: 1, advanced: 1, managedHost: 0);

        Action cppBeforeLog = () => trace.Add("cpp-before-15");
        Action cppAfterLog = () => trace.Add("cpp-after-15");
        Action cppObsLog = () => trace.Add("cpp-obs-15");
        var hLog1 = GCHandle.Alloc(cppBeforeLog);
        var hLog2 = GCHandle.Alloc(cppAfterLog);
        var hLog3 = GCHandle.Alloc(cppObsLog);
        try
        {
            int cppBeforeCalls = 0, cppAfterCalls = 0, cppObsCalls = 0;
            uint cppAfterFlags = 0, cppObsFlags = 0;
            ulong cppAfterRet = 0, cppObsRet = 0;
            ulong hCppBefore = 0, hCppAfter = 0, hCppObs = 0;

            Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sid, 15, "cpp-before-15",
                addArg0: 3, addStack4: 0, doCancel: 0, cancelRet: 0, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0,
                reenterFuncId: 0, &cppBeforeCalls, null, null, &TrampolineAction, (void*)GCHandle.ToIntPtr(hLog1), &hCppBefore));
            Assert.Equal(0, Native.unified_native_sub_after(rig.NativeHost, cppOwner, sid, 15, "cpp-after-15",
                tryMutateRet: 1, mutateRetVal: 99999, &cppAfterCalls, &cppAfterFlags, &cppAfterRet, null,
                &TrampolineAction, (void*)GCHandle.ToIntPtr(hLog2), &hCppAfter));
            Assert.Equal(0, Native.unified_native_sub_observe(rig.NativeHost, cppOwner, sid, 15, "cpp-obs-15",
                nestedCallFuncId: 0, &cppObsCalls, &cppObsFlags, &cppObsRet, null,
                &TrampolineAction, (void*)GCHandle.ToIntPtr(hLog3), &hCppObs));

            HookHandle? hGfBefore = null, hGfAfter = null, hGfObs = null;
            rig.RunAs(gfMod, () =>
            {
                var r1 = GameFunctions.Before("orchard:api.harvest", (ref GameFunctionCall c) =>
                {
                    var cur = c.ArgInt(0);
                    trace.Add($"gf-before-10({cur})");
                    c.SetArgInt(0, cur + 4);
                }, priority: 10);
                Assert.True(r1.Ok, r1.Reason);
                hGfBefore = r1.Handle;

                var r2 = GameFunctions.After("orchard:api.harvest", (ref GameFunctionCall c) =>
                {
                    trace.Add($"gf-after-10({c.ArgInt(0)}->{c.RetInt()})");
                    c.SetRetInt(77777); // Must be ignored (dynamic After is read-only)
                }, priority: 10);
                Assert.True(r2.Ok, r2.Reason);
                hGfAfter = r2.Handle;

                var r3 = GameFunctions.Observe("orchard:api.harvest", (ref GameFunctionCall c) =>
                    trace.Add($"gf-obs-10({c.ArgInt(0)}->{c.RetInt()})"), priority: 10);
                Assert.True(r3.Ok, r3.Reason);
                hGfObs = r3.Handle;
            });

            // Unified subscriber count reflects all 6 typed + 3 C++ + 3 managed GF = 12 subscribers, 1 live entry!
            Assert.Equal(12, GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);
            Assert.Equal(12, Registries.GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);

            // Direction A1: Typed consumer TryCall (10 -> +1=11 -> +3=14 -> +4=18 -> +2=20 -> orig*10 = 200)
            rig.Step("typed_hi", api =>
            {
                var res = typedCall.TryCall(api.World, 10u);
                Assert.True(res.Succeeded);
                Assert.Equal(200u, res.Value);
            });

            string[] expectedOrder =
            [
                "typed-before-20(10)",
                "cpp-before-15",
                "gf-before-10(14)",
                "typed-before-5(18)",
                "orig(20)",
                "typed-after-5(20->200)",
                "gf-after-10(20->200)",
                "cpp-after-15",
                "typed-after-20(20->200)",
                "typed-obs-20(20->200)",
                "cpp-obs-15",
                "gf-obs-10(20->200)",
                "typed-obs-5(20->200)",
            ];
            Assert.Equal(expectedOrder, trace);
            Assert.Equal(1, originals);
            Assert.Equal(200UL, cppAfterRet);
            Assert.Equal(200UL, cppObsRet);

            // Direction A2: Provider Dispatch enters the exact same plan once!
            trace.Clear();
            rig.Step("orchard", api =>
            {
                var res = source.Dispatch(api.World, 10u);
                Assert.True(res.Succeeded);
                Assert.Equal(200u, res.Value);
            });
            Assert.Equal(expectedOrder, trace);
            Assert.Equal(2, originals);

            // Direction B: Native C++ api->call enters the exact same plan once!
            trace.Clear();
            ulong nativeRax = 0;
            Assert.Equal(0, Native.unified_native_call(rig.NativeHost, cppOwner, sid, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &nativeRax, null, null));
            Assert.Equal(200UL, nativeRax);
            Assert.Equal(expectedOrder, trace);
            Assert.Equal(3, originals);

            hGfBefore?.Dispose();
            hGfAfter?.Dispose();
            hGfObs?.Dispose();
            Assert.Equal(0, Native.unified_native_unsubscribe(rig.NativeHost, hCppBefore));
            Assert.Equal(0, Native.unified_native_unsubscribe(rig.NativeHost, hCppAfter));
            Assert.Equal(0, Native.unified_native_unsubscribe(rig.NativeHost, hCppObs));
            Assert.Equal(6, GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);
        }
        finally
        {
            hLog1.Free();
            hLog2.Free();
            hLog3.Free();
        }
    }

    [Fact]
    public void SixArgumentScalarFloatDoubleAndStackSignatureInteroperatesThroughNativeCallAndHooks()
    {
        using var rig = UnifiedRig.Create();

        var tupleInput = new JsonObject
        {
            ["fields"] = new JsonArray(
                new JsonObject { ["name"] = "a", ["type"] = "i32" },
                new JsonObject { ["name"] = "b", ["type"] = "f32" },
                new JsonObject { ["name"] = "c", ["type"] = "f64" },
                new JsonObject { ["name"] = "d", ["type"] = "u64" },
                new JsonObject { ["name"] = "e", ["type"] = "i16" },
                new JsonObject { ["name"] = "f", ["type"] = "bool" }),
        };

        rig.Plan(
            LibraryGameDispatchHarness.GamePackage("calc", provides: [
                new("api.compute", InputShape: tupleInput, Output: "f64"),
            ]),
            LibraryGameDispatchHarness.GamePackage("typed_editor", uses: [
                new("calc", "api.compute", InputShape: tupleInput, Output: "f64"),
            ]));

        var key = rig.GameKey<(int, float, double, ulong, short, bool), double>("calc:api.compute");
        var originals = 0;
        rig.Stage("calc", api => api.Define(key, req =>
        {
            originals++;
            var sum = req.Item1 + req.Item2 + req.Item3 + req.Item4 + req.Item5 + (req.Item6 ? 100.0 : 0.0);
            return LibraryAnswer<double>.Accept(sum);
        }), advanced: true);

        rig.Stage("typed_editor", api =>
        {
            api.Before(key, req => LibraryGameChange<(int, float, double, ulong, short, bool), double>.Edit(
                (req.Item1 + 1, req.Item2, req.Item3, req.Item4, (short)(req.Item5 + 2), req.Item6)), priority: 20);
        }, advanced: true);
        rig.Publish();

        var sid = LibraryGameCatalog.DeriveStableId("calc:api.compute");
        const ulong cppOwner = 9002;
        Native.unified_set_owner(rig.NativeHost, cppOwner, "native:cpp-stack", alive: 1, advanced: 1, managedHost: 0);

        // C++ Before modifies gpr[0] (+10), xmm[1] (+0.5f), and stack[0] (arg 4, +5).
        int calls = 0, disabled = 0;
        ulong hBefore = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sid, 10, "cpp-stack-edit",
            addArg0: 10, addStack4: 5, doCancel: 0, cancelRet: 0, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0.5f,
            reenterFuncId: 0, &calls, &disabled, null, null, null, &hBefore));

        // C++ api->call passes (100, 1.5f, 2.25d, 10UL, 20, true)
        // After typed(+1 on arg0, +2 on arg4) and cpp(+10 on arg0, +0.5f on arg1, +5 on arg4):
        // (111, 2.0f, 2.25d, 10UL, 27, true) -> 111 + 2 + 2.25 + 10 + 27 + 100 = 252.25
        double retD = 0;
        var rc = Native.unified_native_call(rig.NativeHost, cppOwner, sid,
            gpr0: 100, gpr1: 0, gpr2: 0, gpr3: 10,
            f0: 0, f1: 1.5f, d2: 2.25,
            s4: 20, s5: 1, s6: 0, hasStack: 1,
            outRax: null, outF0r: null, outD0r: &retD);
        Assert.Equal(0, rc);
        Assert.Equal(252.25, retD, precision: 6);
        Assert.Equal(1, calls);
        Assert.Equal(0, disabled);
        Assert.Equal(1, originals);

        // C++ Before injecting NaN into float arg1 is caught, rolled back, and disabled!
        int nanCalls = 0, nanDisabled = 0;
        ulong hNan = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sid, 5, "cpp-nan",
            addArg0: 0, addStack4: 0, doCancel: 0, cancelRet: 0, throwCpp: 0, setNanF32Arg1: 1, addF32Arg1: 0,
            reenterFuncId: 0, &nanCalls, &nanDisabled, null, null, null, &hNan));
        retD = 0;
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, cppOwner, sid,
            gpr0: 100, gpr1: 0, gpr2: 0, gpr3: 10,
            f0: 0, f1: 1.5f, d2: 2.25,
            s4: 20, s5: 1, s6: 0, hasStack: 1,
            outRax: null, outF0r: null, outD0r: &retD));
        Assert.Equal(252.25, retD, precision: 6);
        Assert.Equal(1, nanCalls);
        Assert.Equal(1, nanDisabled);
    }

    [Fact]
    public void OverrideArbitrationOriginalOnceFallbackAndUnifiedConflictsAcrossTypedAndNative()
    {
        using var rig = UnifiedRig.Create();

        var boundedOut = LibraryGameDispatchHarness.BoundedU32(0, 1000);
        rig.Plan(
            LibraryGameDispatchHarness.GamePackage("orchard", provides: [new("api.harvest", OutputShape: boundedOut)]),
            LibraryGameDispatchHarness.GamePackage("typed_ov1", uses: [new("orchard", "api.harvest", OutputShape: boundedOut)]),
            LibraryGameDispatchHarness.GamePackage("typed_ov2", uses: [new("orchard", "api.harvest", OutputShape: boundedOut)]),
            LibraryGameDispatchHarness.GamePackage("gf_ov", uses: [new("orchard", "api.harvest", OutputShape: boundedOut)]));

        var key = rig.GameKey<uint, uint>("orchard:api.harvest");
        var originals = 0;
        LibraryBinding<uint, uint> call = default;

        rig.Stage("orchard", api => api.Define(key, x =>
        {
            originals++;
            return LibraryAnswer<uint>.Accept(x * 10u);
        }), advanced: true);

        rig.Stage("typed_ov1", api =>
        {
            call = api.Bind(key);
            api.Override(key, (x, orig) =>
            {
                var r = orig.Invoke(x);
                return r.TryGetValue(out var v) ? LibraryAnswer<uint>.Accept(v + 1u) : r;
            });
        }, advanced: true);

        var typedOv2 = rig.Stage("typed_ov2", _ => { }, advanced: true);
        var gfOv = rig.Stage("gf_ov", _ => { }, advanced: true);
        rig.Publish();

        var sid = LibraryGameCatalog.DeriveStableId("orchard:api.harvest");
        const ulong cppOwner = 9003;
        Native.unified_set_owner(rig.NativeHost, cppOwner, "native:cpp-ov", alive: 1, advanced: 1, managedHost: 0);

        // 1. Register C++ native override that calls call_original TWICE -> provider original runs ONCE!
        int cppCalls = 0, origRc1 = -1, origRc2 = -1, cppDisabled = 0;
        ulong hCppOv = 0;
        Assert.Equal(0, Native.unified_native_sub_override(rig.NativeHost, cppOwner, sid, 0, "cpp-ov",
            arg0Add: 1, retAdd: 2, callOrigTimes: 2, useCustomRet: 0, customRet: 0,
            throwBeforeOrig: 0, throwAfterOrig: 0, &cppCalls, &origRc1, &origRc2, &cppDisabled, null, null, &hCppOv));

        // 2. Register C# GameFunctions.Override AFTER C++ override -> C# GF override wins!
        HookHandle? hGfOv = null;
        var gfOvCalls = 0;
        rig.RunAs(gfOv, () =>
        {
            var r = GameFunctions.Override("orchard:api.harvest", (ref GameFunctionCall c) =>
            {
                gfOvCalls++;
                c.SetArgInt(0, c.ArgInt(0) + 2);
                c.CallOriginal();
                c.CallOriginal(); // Second CallOriginal MUST be a no-op returning cached original!
                c.SetRetInt(c.RetInt() + 3);
            });
            Assert.True(r.Ok, r.Reason);
            hGfOv = r.Handle;
        });

        // Unified conflict view across all 3 owners (typed + C++ + C# GF): latest (mod:gf_ov) wins!
        var info = GameFunctions.Find("orchard:api.harvest")!;
        Assert.Equal(3, info.OverrideCount);
        Assert.Equal(1, info.ConflictCount);
        var gfConflict = Assert.Single(GameFunctions.Conflicts(), c => c.FunctionId == "orchard:api.harvest");
        Assert.Equal("mod:gf_ov", gfConflict.Winner);
        Assert.Equal(["mod:typed_ov1", "native:cpp-ov"], gfConflict.Losers);
        var regConflict = Assert.Single(Registries.GameFunctions.Conflicts(), c => c.FunctionId == "orchard:api.harvest");
        Assert.Equal("mod:gf_ov", regConflict.Winner);
        Assert.Equal(["mod:typed_ov1", "native:cpp-ov"], regConflict.Losers);

        // Call runs mod:gf_ov: (5 + 2) * 10 + 3 = 73, provider original called ONCE!
        rig.Step("typed_ov1", api => Assert.Equal(73u, call.TryCall(api.World, 5u).Value));
        Assert.Equal(1, originals);
        Assert.Equal(1, gfOvCalls);
        Assert.Equal(0, cppCalls);

        // 3. Remove C# GF override -> C++ override now wins and calls call_original TWICE (original runs ONCE!)
        hGfOv!.Dispose();
        var gfConflict2 = Assert.Single(GameFunctions.Conflicts(), c => c.FunctionId == "orchard:api.harvest");
        Assert.Equal("native:cpp-ov", gfConflict2.Winner);
        Assert.Equal(["mod:typed_ov1"], gfConflict2.Losers);

        rig.Step("typed_ov1", api => Assert.Equal(62u, call.TryCall(api.World, 5u).Value)); // (5 + 1) * 10 + 2 = 62
        Assert.Equal(2, originals);
        Assert.Equal(1, cppCalls);
        Assert.Equal(0, origRc1);
        Assert.Equal(0, origRc2);

        // 4. Register a newer typed override -> typed_ov2 wins over native:cpp-ov!
        LibrarySubscription typedOv2Sub = default;
        rig.Step("typed_ov2", api =>
        {
            typedOv2Sub = api.Override(key, (x, orig) =>
            {
                var r = orig.Invoke(x);
                return r.TryGetValue(out var v) ? LibraryAnswer<uint>.Accept(v + 5u) : r;
            });
        });
        Assert.Equal("mod:typed_ov2", Assert.Single(GameFunctions.Conflicts()).Winner);
        rig.Step("typed_ov1", api => Assert.Equal(55u, call.TryCall(api.World, 5u).Value));
        Assert.Equal(3, originals);
        typedOv2Sub.Dispose();

        // 5. Invalid-reply C++ override AFTER call_original -> disabled, preserves original WITHOUT calling original twice!
        int badAfterCalls = 0, badAfterDisabled = 0;
        ulong hBadAfter = 0;
        Assert.Equal(0, Native.unified_native_sub_override(rig.NativeHost, cppOwner, sid, 0, "cpp-bad-after",
            arg0Add: 0, retAdd: 0, callOrigTimes: 1, useCustomRet: 1, customRet: 9999, // > 1000 bound!
            throwBeforeOrig: 0, throwAfterOrig: 0, &badAfterCalls, null, null, &badAfterDisabled, null, null, &hBadAfter));
        rig.Step("typed_ov1", api => Assert.Equal(50u, call.TryCall(api.World, 5u).Value));
        Assert.Equal(4, originals); // Provider original ran ONCE, not twice!
        Assert.Equal(1, badAfterCalls);
        Assert.Equal(1, badAfterDisabled);

        // 6. Faulting C++ override BEFORE call_original -> disabled, falls back to provider original ONCE!
        int badBeforeCalls = 0, badBeforeDisabled = 0;
        ulong hBadBefore = 0;
        Assert.Equal(0, Native.unified_native_sub_override(rig.NativeHost, cppOwner, sid, 0, "cpp-throw-before",
            arg0Add: 0, retAdd: 0, callOrigTimes: 0, useCustomRet: 0, customRet: 0,
            throwBeforeOrig: 1, throwAfterOrig: 0, &badBeforeCalls, null, null, &badBeforeDisabled, null, null, &hBadBefore));
        rig.Step("typed_ov1", api => Assert.Equal(50u, call.TryCall(api.World, 5u).Value));
        Assert.Equal(5, originals);
        Assert.Equal(1, badBeforeCalls);
        Assert.Equal(1, badBeforeDisabled);

        // 7. Faulting C++ override AFTER call_original -> disabled, preserves original WITHOUT double-calling!
        int throwAfterCalls = 0, throwAfterDisabled = 0;
        ulong hThrowAfter = 0;
        Assert.Equal(0, Native.unified_native_sub_override(rig.NativeHost, cppOwner, sid, 0, "cpp-throw-after",
            arg0Add: 0, retAdd: 0, callOrigTimes: 1, useCustomRet: 0, customRet: 0,
            throwBeforeOrig: 0, throwAfterOrig: 1, &throwAfterCalls, null, null, &throwAfterDisabled, null, null, &hThrowAfter));
        rig.Step("typed_ov1", api => Assert.Equal(50u, call.TryCall(api.World, 5u).Value));
        Assert.Equal(6, originals);
        Assert.Equal(1, throwAfterCalls);
        Assert.Equal(1, throwAfterDisabled);
    }

    [Fact]
    public void PermissionsValidationReadOnlyObserveIncompatibleSignaturesAndSecurityRefusals()
    {
        using var rig = UnifiedRig.Create();

        var textShape = new JsonObject { ["type"] = "text", ["maxBytes"] = 64 };
        rig.Plan(
            LibraryGameDispatchHarness.GamePackage("perms", provides: [
                new("api.noEditOrCancel", Modes: ["after", "before", "call", "observe"]),
                new("api.hookOnly", Modes: ["before", "cancel", "observe"]),
                new("api.richText", InputShape: textShape, OutputShape: textShape),
                new("api.mutate", Effect: "mutation"),
            ]),
            LibraryGameDispatchHarness.GamePackage("user", uses: [
                new("perms", "api.noEditOrCancel", Modes: ["after", "before", "call", "observe"]),
                new("perms", "api.hookOnly", Modes: ["before", "cancel", "observe"]),
                new("perms", "api.richText", InputShape: textShape, OutputShape: textShape),
                new("perms", "api.mutate", Effect: "mutation"),
            ]));

        var kNoEdit = rig.GameKey<uint, uint>("perms:api.noEditOrCancel");
        var kHookOnly = rig.GameKey<uint, uint>("perms:api.hookOnly");
        var kRich = rig.GameKey<string, string>("perms:api.richText");
        var kMutate = rig.GameKey<uint, uint>("perms:api.mutate");

        LibraryGameSource<uint, uint> hookOnlySource = default;
        LibraryBinding<string, string> richCall = default;
        var mutateRuns = 0;

        rig.Stage("perms", api =>
        {
            api.Define(kNoEdit, x => LibraryAnswer<uint>.Accept(x * 2u));
            hookOnlySource = api.Define(kHookOnly, x => LibraryAnswer<uint>.Accept(x + 100u));
            api.Define(kRich, s => LibraryAnswer<string>.Accept("ok:" + s));
            api.Define(kMutate, x => { mutateRuns++; return LibraryAnswer<uint>.Accept(x + 1u); });
        }, advanced: true);

        var user = rig.Stage("user", api => { richCall = api.Bind(kRich); }, advanced: true);
        rig.Publish();

        var sidNoEdit = LibraryGameCatalog.DeriveStableId("perms:api.noEditOrCancel");
        var sidHookOnly = LibraryGameCatalog.DeriveStableId("perms:api.hookOnly");
        var sidRich = LibraryGameCatalog.DeriveStableId("perms:api.richText");
        var sidMutate = LibraryGameCatalog.DeriveStableId("perms:api.mutate");
        const ulong cppOwner = 9004;
        Native.unified_set_owner(rig.NativeHost, cppOwner, "native:cpp-sec", alive: 1, advanced: 1, managedHost: 0);

        // 1. Native Before trying to edit when 'edit' mode absent -> rolled back & disabled!
        int editCalls = 0, editDisabled = 0;
        ulong hBadEdit = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sidNoEdit, 10, "illegal-edit",
            addArg0: 5, addStack4: 0, doCancel: 0, cancelRet: 0, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0,
            reenterFuncId: 0, &editCalls, &editDisabled, null, null, null, &hBadEdit));
        ulong rax = 0;
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, cppOwner, sidNoEdit, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(20UL, rax); // Original received unedited 10!
        Assert.Equal(1, editCalls);
        Assert.Equal(1, editDisabled);

        // 2. Native Before trying to cancel when 'cancel' mode absent -> rolled back & disabled!
        int cancelCalls = 0, cancelDisabled = 0;
        ulong hBadCancel = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sidNoEdit, 10, "illegal-cancel",
            addArg0: 0, addStack4: 0, doCancel: 1, cancelRet: 999, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0,
            reenterFuncId: 0, &cancelCalls, &cancelDisabled, null, null, null, &hBadCancel));
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, cppOwner, sidNoEdit, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(20UL, rax);
        Assert.Equal(1, cancelCalls);
        Assert.Equal(1, cancelDisabled);

        // 3. Read-only native Observe attempting nested mutation call -> refused with KILN_GF_ERR_MODE_DENIED (201)!
        int obsCalls = 0, nestedRc = 0;
        ulong hObsMut = 0;
        Assert.Equal(0, Native.unified_native_sub_observe(rig.NativeHost, cppOwner, sidNoEdit, 0, "obs-try-mutate",
            nestedCallFuncId: sidMutate, &obsCalls, null, null, &nestedRc, null, null, &hObsMut));
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, cppOwner, sidNoEdit, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(1, obsCalls);
        Assert.Equal(GameFunctionsNative.ErrModeDenied, nestedRc);
        Assert.Equal(0, mutateRuns);

        // 4. Hook-only function: native api->call refused (ErrModeDenied), while native Before cancel works via Dispatch!
        Assert.Equal(GameFunctionsNative.ErrModeDenied,
            Native.unified_native_call(rig.NativeHost, cppOwner, sidHookOnly, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        int hookOnlyCancel = 0, hookOnlyObs = 0;
        uint hookOnlyObsFlags = 0;
        ulong hookOnlyObsRet = 0, hHoBefore = 0, hHoObs = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sidHookOnly, 10, "ho-cancel",
            addArg0: 0, addStack4: 0, doCancel: 1, cancelRet: 42, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0,
            reenterFuncId: 0, &hookOnlyCancel, null, null, null, null, &hHoBefore));
        Assert.Equal(0, Native.unified_native_sub_observe(rig.NativeHost, cppOwner, sidHookOnly, 0, "ho-obs",
            nestedCallFuncId: 0, &hookOnlyObs, &hookOnlyObsFlags, &hookOnlyObsRet, null, null, null, &hHoObs));
        rig.Step("perms", api => Assert.Equal(42u, hookOnlySource.Dispatch(api.World, 5u).Value));
        Assert.Equal(1, hookOnlyCancel);
        Assert.Equal(1, hookOnlyObs);
        Assert.NotEqual(0u, hookOnlyObsFlags & GameFunctionsNative.CallCancelled);
        Assert.Equal(42UL, hookOnlyObsRet);

        // 5. Rich string contract: visible in registry, native call/subscribe visibly return ErrIncompatibleSignature (205),
        //    while typed ModLibraries consumer works!
        Assert.NotNull(GameFunctions.Find("perms:api.richText"));
        Assert.Equal("community", Registries.GameFunctions.Find("perms:api.richText")!.Stability);
        Assert.Equal(GameFunctionsNative.ErrIncompatibleSignature,
            Native.unified_native_call(rig.NativeHost, cppOwner, sidRich, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        ulong hRich = 0;
        Assert.Equal(GameFunctionsNative.ErrIncompatibleSignature,
            Native.unified_native_sub_before(rig.NativeHost, cppOwner, sidRich, 0, "rich-bad",
                0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null, &hRich));
        rig.RunAs(user, () =>
        {
            var r = GameFunctions.Before("perms:api.richText", (ref GameFunctionCall _) => { });
            Assert.False(r.Ok);
            Assert.Contains("signature", r.Reason ?? "", StringComparison.OrdinalIgnoreCase);
        });
        rig.Step("user", api => Assert.Equal("ok:hello", richCall.TryCall(api.World, "hello").Value));

        // 6. Security & non-bypass refusals on dynamic entries:
        Assert.Equal(GameFunctionsNative.ErrModeDenied,
            Native.unified_native_call_ex(rig.NativeHost, cppOwner, sidMutate, 1, GameFunctionsNative.CallExBypassAll, &rax));
        Assert.Equal(GameFunctionsNative.ErrModeDenied,
            Native.unified_native_call_ex(rig.NativeHost, cppOwner, sidMutate, 1, GameFunctionsNative.CallExDownstream, &rax));
        nuint target = 0x9999;
        Assert.Equal(GameFunctionsNative.ErrUseSlowCall,
            Native.unified_native_prepare_call(rig.NativeHost, cppOwner, sidMutate, 0, &target));
        Assert.Equal((nuint)0, target);
        Assert.Equal(GameFunctionsNative.ErrModeDenied,
            Native.unified_native_prepare_call(rig.NativeHost, cppOwner, sidMutate, GameFunctionsNative.CallExBypassAll, &target));
        Assert.Equal((nuint)0, Native.unified_native_address(rig.NativeHost, sidMutate));
        Assert.Equal(GameFunctionsNative.ErrModeDenied, Native.unified_native_set_fake(rig.NativeHost, sidMutate));
        Assert.Equal(GameFunctionsNative.ErrModeDenied, Native.unified_native_invoke_hook_for_test(rig.NativeHost, sidMutate));
        rig.RunAs(user, () =>
        {
            Assert.False(GameFunctions.TapObserve("perms:api.mutate", "any", (ref Registers _, nuint _) => { }).Ok);
            Assert.False(GameFunctions.TapModify("perms:api.mutate", "any", (ref Registers _, nuint _) => { }).Ok);
        });

        // 7. Wrong thread & re-entrant native call refusals:
        Native.unified_set_on_thread(rig.NativeHost, 0);
        Assert.Equal(GameFunctionsNative.WrongThread,
            Native.unified_native_call(rig.NativeHost, cppOwner, sidMutate, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Native.unified_set_on_thread(rig.NativeHost, 1);

        int reenterNestedRc = 0;
        ulong hReenter = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, cppOwner, sidMutate, 0, "reenter",
            0, 0, 0, 0, 0, 0, 0, reenterFuncId: sidMutate, null, null, &reenterNestedRc, null, null, &hReenter));
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, cppOwner, sidMutate, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(GameFunctionsNative.InvalidArgument, reenterNestedRc);
        Assert.Equal(nameof(LibraryStatus.Reentrant), rig.Owner("perms").Members["perms:api.mutate"].LastCallRefusal?.Reason);
        Assert.Equal(1, mutateRuns);
    }

    [Fact]
    public void ManagedGameFunctionsExceptionsRollbackStackArgsFailOpenOnceAndClientSideWorks()
    {
        // 1. Server host: managed GameFunctions.Before throwing after stack-arg edit rolls back cleanly,
        //    and managed GameFunctions.Override throwing before/after CallOriginal runs original ONCE!
        using (var rig = UnifiedRig.Create(KilnAbi.SideServer))
        {
            var stackInput = new JsonObject
            {
                ["fields"] = new JsonArray(
                    new JsonObject { ["name"] = "a", ["type"] = "i32" },
                    new JsonObject { ["name"] = "b", ["type"] = "i32" },
                    new JsonObject { ["name"] = "c", ["type"] = "i32" },
                    new JsonObject { ["name"] = "d", ["type"] = "i32" },
                    new JsonObject { ["name"] = "e", ["type"] = "i32" }),
            };
            rig.Plan(
                LibraryGameDispatchHarness.GamePackage("stackmod", provides: [
                    new("api.sum5", InputShape: stackInput, Output: "i32"),
                ]),
                LibraryGameDispatchHarness.GamePackage("faulty_gf", uses: [
                    new("stackmod", "api.sum5", InputShape: stackInput, Output: "i32"),
                ]));

            var key = rig.GameKey<(int, int, int, int, int), int>("stackmod:api.sum5");
            var originals = 0;
            rig.Stage("stackmod", api => api.Define(key, r =>
            {
                originals++;
                return LibraryAnswer<int>.Accept(r.Item1 + r.Item2 + r.Item3 + r.Item4 + r.Item5);
            }), advanced: true);
            var faulty = rig.Stage("faulty_gf", _ => { }, advanced: true);
            rig.Publish();

            var sid = LibraryGameCatalog.DeriveStableId("stackmod:api.sum5");
            HookHandle? hBeforeThrow = null;
            rig.RunAs(faulty, () =>
            {
                var r = GameFunctions.Before("stackmod:api.sum5", (ref GameFunctionCall c) =>
                {
                    c.SetArgInt(0, 9999);
                    c.SetArgInt(4, 8888); // Stack slot 0 (pos 4)
                    throw new InvalidOperationException("managed-before-boom");
                }, priority: 10);
                Assert.True(r.Ok, r.Reason);
                hBeforeThrow = r.Handle;
            });

            // Exception inside managed Before MUST roll back BOTH gpr[0] AND stack[0]!
            ulong rax = 0;
            Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sid, 1, 2, 3, 4, 0, 0, 0, 5, 0, 0, 1, &rax, null, null));
            Assert.Equal(15UL, rax);
            Assert.Equal(1, originals);
            hBeforeThrow!.Dispose();

            // Managed Override throwing BEFORE CallOriginal -> fails open to original ONCE.
            HookHandle? hOvBefore = null;
            rig.RunAs(faulty, () =>
            {
                var r = GameFunctions.Override("stackmod:api.sum5", (ref GameFunctionCall _) =>
                    throw new InvalidOperationException("managed-ov-before"));
                Assert.True(r.Ok, r.Reason);
                hOvBefore = r.Handle;
            });
            Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sid, 1, 2, 3, 4, 0, 0, 0, 5, 0, 0, 1, &rax, null, null));
            Assert.Equal(15UL, rax);
            Assert.Equal(2, originals);
            hOvBefore!.Dispose();

            // Managed Override calling CallOriginal, corrupting RetInt, then throwing -> restores original return WITHOUT calling original twice!
            HookHandle? hOvAfter = null;
            rig.RunAs(faulty, () =>
            {
                var r = GameFunctions.Override("stackmod:api.sum5", (ref GameFunctionCall c) =>
                {
                    c.CallOriginal();
                    c.SetRetInt(77777);
                    throw new InvalidOperationException("managed-ov-after");
                });
                Assert.True(r.Ok, r.Reason);
                hOvAfter = r.Handle;
            });
            Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sid, 1, 2, 3, 4, 0, 0, 0, 5, 0, 0, 1, &rax, null, null));
            Assert.Equal(15UL, rax);
            Assert.Equal(3, originals);
            hOvAfter!.Dispose();
        }

        // 2. Client-side host & LibraryRole.Client community function interoperates through native core!
        using (var clientRig = UnifiedRig.Create(KilnAbi.SideClient))
        {
            clientRig.Runtime.WorldChanged(LibraryRole.Client, 1, "client-world");
            clientRig.Runtime.BeginTick(LibraryRole.Client);
            clientRig.Plan(ManifestSide.Client,
                LibraryGameDispatchHarness.GamePackage("hudmod", provides: [new("api.hudScale", Client: true)], client: true));
            var cKey = clientRig.GameKey<uint, uint>("hudmod:api.hudScale");
            clientRig.Stage("hudmod", api => api.Define(cKey, x => LibraryAnswer<uint>.Accept(x * 3u)), advanced: true);
            clientRig.Publish();

            var info = GameFunctions.Find("hudmod:api.hudScale");
            Assert.NotNull(info);
            Assert.Equal(GameFunctionSide.Client, info.Side);
            Assert.Equal(GameFunctionThread.ClientMain, info.Thread);
            Assert.Equal("client", Registries.GameFunctions.Find("hudmod:api.hudScale")!.Side);

            ulong rax = 0;
            Assert.Equal(0, Native.unified_native_call(clientRig.NativeHost, 0, info.StableId, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
            Assert.Equal(21UL, rax);
        }
    }

    [Fact]
    public void LifecycleDisableReloadRevokedOwnersCollisionRetentionAndReentrantUnload()
    {
        using var rig = UnifiedRig.Create();

        // 1. Mod disable freezes immediately; reload preserves StableId & invalidates stale handles;
        //    revoked subscriber owner cleans up; revoked provider owner retires entry & drains Outstanding.
        rig.Plan(LibraryGameDispatchHarness.GamePackage("orchard", provides: [new("api.harvest")]));
        var key = rig.GameKey<uint, uint>("orchard:api.harvest");
        var provider1 = rig.Stage("orchard", api => api.Define(key, x => LibraryAnswer<uint>.Accept(x + 1u)), advanced: true);
        rig.Publish();

        var sid = LibraryGameCatalog.DeriveStableId("orchard:api.harvest");
        const ulong subOwner = 9101;
        Native.unified_set_owner(rig.NativeHost, subOwner, "native:sub-revoke", alive: 1, advanced: 1, managedHost: 0);

        int subCalls = 0;
        ulong hSub = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, subOwner, sid, 0, "revokable",
            addArg0: 10, addStack4: 0, doCancel: 0, cancelRet: 0, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0,
            reenterFuncId: 0, &subCalls, null, null, null, null, &hSub));
        Assert.Equal(1, GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);

        ulong rax = 0;
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, subOwner, sid, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(16UL, rax);
        Assert.Equal(1, subCalls);

        // Revoke subscriber owner -> subscription removed, counts drop to 0, calls skip it!
        Assert.Equal(1u, Native.unified_revoke_owner(rig.NativeHost, subOwner));
        Assert.Equal(0, GameFunctions.Find("orchard:api.harvest")!.SubscriberCount);
        Assert.Equal(GameFunctionsNative.NotFound, Native.unified_native_unsubscribe(rig.NativeHost, hSub));
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sid, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(6UL, rax);
        Assert.Equal(1, subCalls);

        // Mod disable freezes immediately!
        provider1.Mod.Disabled = true;
        rig.Runtime.NotifyModDisabled(provider1.Mod);
        Assert.Equal(GameFunctionState.Unavailable, GameFunctions.Find("orchard:api.harvest")!.State);
        Assert.False(GameFunctions.IsResolved("orchard:api.harvest"));
        Assert.Equal(GameFunctionsNative.Unavailable,
            Native.unified_native_call(rig.NativeHost, 0, sid, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));

        // Unload & reload same canonical ID -> preserves StableId, fresh generation, drained Outstanding!
        Assert.Null(provider1.Close());
        Assert.Null(GameFunctions.Find("orchard:api.harvest"));

        rig.Plan(LibraryGameDispatchHarness.GamePackage("orchard", provides: [new("api.harvest")]));
        var provider2 = rig.Stage("orchard", api => api.Define(key, x => LibraryAnswer<uint>.Accept(x + 100u)), advanced: true);
        rig.Publish();
        Assert.Equal(sid, GameFunctions.Find("orchard:api.harvest")!.StableId);
        Assert.Equal(0, Native.unified_native_call(rig.NativeHost, 0, sid, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
        Assert.Equal(105UL, rax);

        // Re-entrant unload from inside a live native C++ Before callback -> zero deadlock & Outstanding drains cleanly!
        const ulong reentOwner = 9102;
        Native.unified_set_owner(rig.NativeHost, reentOwner, "native:reent", alive: 1, advanced: 1, managedHost: 0);
        string? reentCloseMsg = null;
        Action triggerUnload = () => reentCloseMsg = provider2.Close();
        var hUnloadCb = GCHandle.Alloc(triggerUnload);
        try
        {
            ulong hReent = 0;
            Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, reentOwner, sid, 0, "reent-unload",
                0, 0, 0, 0, 0, 0, 0, 0, null, null, null, &TrampolineAction, (void*)GCHandle.ToIntPtr(hUnloadCb), &hReent));
            _ = Native.unified_native_call(rig.NativeHost, reentOwner, sid, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null);
        }
        finally { hUnloadCb.Free(); }
        // After the in-flight call finishes, release_fn has fired and Outstanding is 0!
        Assert.Equal(0, Volatile.Read(ref provider2.Outstanding));
        Assert.Null(GameFunctions.Find("orchard:api.harvest"));

        // 2. Revoked provider owner retires dynamic entry (and cleans up any orphaned native subscriptions on it)!
        rig.Plan(LibraryGameDispatchHarness.GamePackage("orchard", provides: [new("api.harvest")]));
        var provider3 = rig.Stage("orchard", api => api.Define(key, x => LibraryAnswer<uint>.Accept(x + 2u)), advanced: true);
        rig.Publish();
        Assert.NotNull(GameFunctions.Find("orchard:api.harvest"));
        const ulong orphanOwner = 9103;
        Native.unified_set_owner(rig.NativeHost, orphanOwner, "native:orphan", alive: 1, advanced: 1, managedHost: 0);
        ulong hOrphan = 0;
        Assert.Equal(0, Native.unified_native_sub_before(rig.NativeHost, orphanOwner, sid, 0, "orphan-sub",
            0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null, &hOrphan));
        Assert.Equal(1u, Native.unified_revoke_owner(rig.NativeHost, provider3.Mod.Owner));
        Assert.Null(GameFunctions.Find("orchard:api.harvest"));
        Assert.Equal(GameFunctionsNative.NotFound, Native.unified_native_unsubscribe(rig.NativeHost, hOrphan));
        Assert.Equal(0, Volatile.Read(ref provider3.Outstanding));
        Assert.Null(provider3.Close());

        // 3. Hash collision rollback (live AND post-retirement collision history retention)!
        const uint forcedSid = 0x81234567u;
        Native.unified_set_collision(rig.NativeHost, "alpha:api.one", "beta:api.two", forcedSid);
        rig.Plan(LibraryGameDispatchHarness.GamePackage("alpha", provides: [new("api.one")]));
        var alphaKey = rig.GameKey<uint, uint>("alpha:api.one");
        var alpha = rig.Stage("alpha", api => api.Define(alphaKey, x => LibraryAnswer<uint>.Accept(x)), advanced: true);
        rig.Publish();
        Assert.Equal(forcedSid, GameFunctions.Find("alpha:api.one")!.StableId);

        // Beta publishes two functions: api.safe + colliding api.two -> ENTIRE publication set rolls back!
        rig.Plan(LibraryGameDispatchHarness.GamePackage("beta", provides: [new("api.safe"), new("api.two")]));
        var betaSafeKey = rig.GameKey<uint, uint>("beta:api.safe");
        var betaTwoKey = rig.GameKey<uint, uint>("beta:api.two");
        rig.Stage("beta", api =>
        {
            api.Define(betaSafeKey, x => LibraryAnswer<uint>.Accept(x));
            api.Define(betaTwoKey, x => LibraryAnswer<uint>.Accept(x));
        }, advanced: true);
        var failedLive = rig.Finish();
        Assert.Contains("beta", failedLive);
        Assert.Null(GameFunctions.Find("beta:api.safe"));
        Assert.Null(GameFunctions.Find("beta:api.two"));

        // Retire alpha -> collision history MUST persist through retirement so beta:api.two is STILL rejected!
        Assert.Null(alpha.Close());
        Assert.Null(GameFunctions.Find("alpha:api.one"));
        rig.Plan(LibraryGameDispatchHarness.GamePackage("beta", provides: [new("api.safe"), new("api.two")]));
        rig.Stage("beta", api =>
        {
            api.Define(betaSafeKey, x => LibraryAnswer<uint>.Accept(x));
            api.Define(betaTwoKey, x => LibraryAnswer<uint>.Accept(x));
        }, advanced: true);
        var failedPostRetire = rig.Finish();
        Assert.Contains("beta", failedPostRetire);
        Assert.Null(GameFunctions.Find("beta:api.safe"));
        Assert.Null(GameFunctions.Find("beta:api.two"));
    }

    private string PackageArchive(string project)
    {
        var source = Install(project, project);
        if (project == "OrchardEngine")
        {
            var symbols = Directory.CreateDirectory(Path.Combine(source, "sigdb"));
            File.WriteAllText(Path.Combine(symbols.FullName, "server.json"), "{}");
        }
        var file = source + ".kiln";
        ZipFile.CreateFromDirectory(source, file);
        Directory.Delete(source, true);
        return file;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealPackagedOrchardEngineAdapterPendingInstallRefusalDisposeAndDetourThroughUnifiedCore(bool refuse)
    {
        const string harvest = "orchard:api.harvest";
        const string symbol = "orchard/Harvest";
        PackageArchive("OrchardEngine");
        PackageArchive("Harvester");
        PackageArchive("Fertilizer");

        var nativeHost = Native.unified_make(KilnAbi.SideServer);
        var gfTable = Native.unified_gf_table(nativeHost);
        var hostTable = (NativeLibraryGameRegistry.HostTable*)Native.unified_host_table(nativeHost);
        using var registry = NativeLibraryGameRegistry.FromTable(hostTable)!;
        GameFunctionsNative.UseForTests((GameFunctionsNative.Table*)gfTable);
        GameFunctionsView.UseNativeForTests((GameFunctionsView.NativeTable*)gfTable);

        var origCreateOwner = HookCookies.CreateOwner;
        var host = new FakeHost();
        TestHookTable.Install(typed: true);
        try
        {
            var nextOwner = 500UL;
            var hostWithOwners = new UnifiedFakeHost(nativeHost, host, () => ++nextOwner);
            HookCookies.CreateOwner = _ => 800;
            Native.unified_set_owner(nativeHost, 800, "mod:orchard-hook", alive: 1, advanced: 1, managedHost: 1);

            const nuint site = 0x1357;
            var detourOriginalCalls = 0;
            FakeTyped.Function original = frame =>
            {
                detourOriginalCalls++;
                frame->Rax = frame->Gpr[0] * 2u;
            };
            FakeTyped.SymbolTable[symbol] = site;
            FakeTyped.Functions[site] = frame =>
            {
                var value = frame->Gpr[0];
                var answered = FakeTyped.CallTyped(Assert.Single(TestHookTable.Live), original, f => f->Gpr[0] = value);
                frame->Rax = answered.Rax;
            };
            FakeTyped.InstallReady = 0;

            using var manager = new ModManager(hostWithOwners, ModsDir, DataDir, new ModManagerOptions
            {
                KilnVersion = "0.2.0",
                Libraries = LibraryInstallation.Installed,
                GameRegistry = registry,
                GameSession = (role, token) => role == LibraryRole.Authority && token == 1,
            });
            manager.LoadAll();
            Assert.True(manager.Mods.Count == 3, host.Dump());
            manager.LibraryWorldChanged(LibraryRole.Authority, 1, "unified-world");

            // Side catalog is empty; unified core holds the single live dynamic entry in Unavailable while Pending.
            Assert.Empty(LibraryGameCatalog.Snapshot());
            var sid = LibraryGameCatalog.DeriveStableId(harvest);
            var pendingStatus = Registries.GameFunctions.Find(harvest);
            Assert.NotNull(pendingStatus);
            Assert.Equal("community", pendingStatus.Stability);
            Assert.False(pendingStatus.Available);
            Assert.False(GameFunctions.IsResolved(harvest));

            if (refuse)
            {
                FakeTyped.Refuse = HooksNative.SigMismatch;
                FakeTyped.RefusalText = "unified late refusal";
            }
            FakeTyped.InstallReady = 1;
            manager.Pre(Tick(1), []);

            var afterTick = Registries.GameFunctions.Find(harvest)!;
            Assert.Equal(!refuse, afterTick.Available);
            Assert.Equal(!refuse, GameFunctions.IsResolved(harvest));

            const ulong cppOwner = 9201;
            Native.unified_set_owner(nativeHost, cppOwner, "native:cpp-orchard", alive: 1, advanced: 1, managedHost: 0);

            if (refuse)
            {
                // Late refusal froze the native core entry: native subscribe and call both refuse cleanly!
                ulong hSub = 0, rax = 0;
                Assert.Equal(GameFunctionsNative.Unavailable,
                    Native.unified_native_sub_before(nativeHost, cppOwner, sid, 0, "late", 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null, &hSub));
                Assert.Equal(GameFunctionsNative.Unavailable,
                    Native.unified_native_call(nativeHost, cppOwner, sid, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
            }
            else
            {
                // Installed! Add a real C++ Before (+3) alongside typed Fertilizer (+2):
                // Detour origin with 10 -> Fertilizer +2 = 12, C++ Before +3 = 15, original *2 = 30!
                int cppCalls = 0;
                ulong hSub = 0, rax = 0;
                Assert.Equal(0, Native.unified_native_sub_before(nativeHost, cppOwner, sid, -10, "cpp-boost",
                    addArg0: 3, addStack4: 0, doCancel: 0, cancelRet: 0, throwCpp: 0, setNanF32Arg1: 0, addF32Arg1: 0,
                    reenterFuncId: 0, &cppCalls, null, null, null, null, &hSub));
                Assert.Equal(3, Registries.GameFunctions.Find(harvest)!.SubscriberCount); // Fertilizer (Before+After) + C++ Before!

                // Origin 1: Real game detour fires -> unified plan runs ONCE!
                var beforeDetour = detourOriginalCalls;
                var link = Assert.Single(TestHookTable.Live);
                var detourOut = FakeTyped.CallTyped(link, original, f => f->Gpr[0] = 10);
                Assert.Equal(30UL, detourOut.Rax);
                Assert.Equal(beforeDetour + 1, detourOriginalCalls);
                Assert.Equal(1, cppCalls);

                // Origin 2: Real native C++ api->call -> unified plan runs ONCE (and passthrough prevents double-dispatch)!
                Assert.Equal(0, Native.unified_native_call(nativeHost, cppOwner, sid, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
                Assert.Equal(30UL, rax);
                Assert.Equal(beforeDetour + 2, detourOriginalCalls);
                Assert.Equal(2, cppCalls);

                // Dispose adapter -> freezes native core entry immediately!
                var member = Assert.IsType<LibraryRuntime.Member<uint, uint>>(manager.Find("orchard")!.Library!.Members[harvest]);
                var adapter = Assert.IsType<LibraryGameAdapter<uint, uint>>(member.Call!.Target);
                adapter.Dispose();
                Assert.False(Registries.GameFunctions.Find(harvest)!.Available);
                Assert.False(GameFunctions.IsResolved(harvest));
                Assert.Equal(GameFunctionsNative.Unavailable,
                    Native.unified_native_call(nativeHost, cppOwner, sid, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, &rax, null, null));
            }
        }
        finally
        {
            HookCookies.CreateOwner = origCreateOwner;
            TestHookTable.Uninstall();
            GameFunctionsNative.UseForTests(null);
            GameFunctionsView.UseNativeForTests(null);
            Native.unified_drop(nativeHost);
        }
    }

    private sealed class UnifiedFakeHost(nint nativeHost, FakeHost inner, Func<ulong> allocOwner) : IHostServices
    {
        public ulong OwnerCreate(string id)
        {
            var o = allocOwner();
            Native.unified_set_owner(nativeHost, o, id, alive: 1, advanced: 1, managedHost: 1);
            return o;
        }
        public void OwnerRevoke(ulong owner) => Native.unified_revoke_owner(nativeHost, owner);
        public void Log(LogLevel level, string text) => inner.Log(level, text);
    }
}
#endif
