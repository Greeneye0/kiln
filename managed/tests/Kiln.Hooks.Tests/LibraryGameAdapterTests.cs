// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
extern alias khooks;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Xunit;
using HooksApi = khooks::Kiln.Hooks;

namespace Kiln.Hooks.Tests;

/// <summary>
/// Unit tests for <see cref="LibraryGameAdapter"/>, <see cref="LibraryGameAdapter{TRequest, TReply}"/>,
/// and <see cref="LibraryGameBridge{TRequest, TReply}"/> driven over <see cref="FakeTyped"/> and
/// <see cref="FakeLibraryBroker"/>.
/// </summary>
[Collection("kiln.hooks state")]
public sealed unsafe class LibraryGameAdapterTests : IDisposable
{
    private static readonly nuint BaseAddress = unchecked((nuint)0x140009000UL);
    private static int _seq;

    private readonly Func<string, ulong> _savedCreateOwner = HookCookies.CreateOwner;
    private readonly Func<string, bool> _savedRowOn = TypedHooks.SigRowOn;
    private readonly Action<string> _savedRequireTick = TypedHooks.RequireTick;
    private readonly List<ModContext> _mods = [];
    private readonly FakeLibraryBroker _broker = new();

    public LibraryGameAdapterTests()
    {
        FakeRegistry.Install(typed: true);
        HookCookies.CreateOwner = _ => (ulong)(0x9000 + Interlocked.Increment(ref _seq));
        TypedHooks.SigRowOn = _ => true;
        TypedHooks.RequireTick = _ => { };
    }

    public void Dispose()
    {
        foreach (var mod in _mods)
            TestMods.Retire(mod);
        _mods.Clear();
        HookCookies.CreateOwner = _savedCreateOwner;
        TypedHooks.SigRowOn = _savedRowOn;
        TypedHooks.RequireTick = _savedRequireTick;
        FakeRegistry.Uninstall();
    }

    private FakeLibraryBroker.ModPeer MakePeer(string id, ModSide side = ModSide.Server, ulong owner = 0)
    {
        var mod = FakeLibraryBroker.CreateMod(id, side, advanced: true, owner: owner == 0 ? (ulong)(100 + Interlocked.Increment(ref _seq)) : owner);
        _mods.Add(mod);
        return _broker.RegisterMod(mod);
    }

    private static string ContractJson(
        string id,
        string input = "\"u32\"",
        string output = "\"u32\"",
        string role = "authority",
        string thread = "serverTick",
        string effect = "mutation",
        string units = "fruit",
        string[]? modes = null)
    {
        modes ??= ["after", "before", "call", "cancel", "edit", "observe", "override"];
        var modeJson = string.Join(",", modes.Select(m => $"\"{m}\""));
        return $"{{\"effect\":\"{effect}\",\"id\":\"{id}\",\"input\":{input},\"kind\":\"gameFunction\",\"major\":1,\"modes\":[{modeJson}],\"output\":{output},\"role\":\"{role}\",\"scope\":\"world\",\"thread\":\"{thread}\",\"units\":\"{units}\"}}";
    }

    private static LibraryGameFunction<uint, uint> OrchardHarvestKey(
        string owner = "orchard",
        string[]? modes = null,
        string effect = "mutation",
        string role = "authority",
        string thread = "serverTick") =>
        new($"{owner}:api.harvest", ContractJson($"{owner}:api.harvest", role: role, thread: thread, effect: effect, modes: modes));

    private static SigDescriptor RegisterFunction(
        string symbol,
        nuint address,
        SigKind ret,
        SigInvoke invoke,
        FakeTyped.Function body,
        params SigArg[] args)
    {
        var sig = new SigDescriptor(symbol, ret, SizeOf(ret), sret: false, invoke, args);
        FakeTyped.SymbolTable[symbol] = address;
        // Direct calls through CallWithFrame must traverse any installed typed link at this address,
        // matching the real game's detour trampoline so double-dispatch prevention is genuinely exercised.
        FakeTyped.Functions[address] = frame =>
        {
            var link = FakeRegistry.Live.FirstOrDefault(l => l.Kind == HookCookies.Typed && l.Address == address);
            if (link is null)
            {
                Interlocked.Increment(ref FakeTyped.OriginalCalls);
                body(frame);
                return;
            }
            var result = FakeTyped.CallTyped(link, body, f =>
            {
                for (var i = 0; i < 4; i++) f->Gpr[i] = frame->Gpr[i];
                for (var i = 0; i < 64; i++) f->Xmm[i] = frame->Xmm[i];
                if (frame->Stack != null && f->Stack != null)
                    for (var i = 0; i < 16; i++) f->Stack[i] = frame->Stack[i];
            });
            frame->Rax = result.Rax;
            for (var i = 0; i < 16; i++) frame->Xmm0R[i] = result.Xmm0R[i];
        };
        return sig;
    }

    private static uint SizeOf(SigKind kind) => kind switch
    {
        SigKind.S8 or SigKind.U8 or SigKind.Bool => 1,
        SigKind.S16 or SigKind.U16 => 2,
        SigKind.S32 or SigKind.U32 or SigKind.F32 => 4,
        SigKind.S64 or SigKind.U64 or SigKind.F64 or SigKind.Ptr => 8,
        _ => 0,
    };

    private static FakeRegistry.Link LinkAt(nuint address) =>
        Assert.Single(FakeRegistry.Live, l => l.Kind == HookCookies.Typed && l.Address == address);

    // ---- 1. Real game-originated + direct calls through shared LibraryGameSource dispatch once ----

    [Fact]
    public void EngineAndDirectCallsShareOneDispatchChainWithoutDoubleDispatch()
    {
        var provider = MakePeer("orchard");
        var consumerA = MakePeer("fertilizer");
        var consumerB = MakePeer("tally");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0x10;
        var seenNativeArgs = new List<uint>();

        var sig = RegisterFunction(
            "orchard/Harvest",
            addr,
            SigKind.U32,
            SigInvoke.Tick,
            f =>
            {
                var amt = (uint)f->Gpr[0];
                seenNativeArgs.Add(amt);
                f->Rax = amt * 2u;
            },
            new SigArg("amount", SigKind.U32, 4));

        var attach = TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig));
        Assert.True(attach.Ok, attach.Reason);
        Assert.Equal(1, provider.DefineAdapterCalls);
        using var adapter = attach.Adapter!;
        Assert.Equal("orchard:api.harvest", adapter.Id);
        Assert.Equal("orchard/Harvest", adapter.Symbol);
        Assert.Equal(LibraryRole.Authority, adapter.Role);
        Assert.Equal(HookRegistrationState.Installed, adapter.HookState);

        var trace = new List<string>();
        using var beforeHi = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.Before(key, req =>
            {
                trace.Add($"before-hi:{req}");
                return LibraryGameChange<uint, uint>.Edit(req + 5u);
            }, priority: 10));
        using var beforeLo = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.Before(key, req =>
            {
                trace.Add($"before-lo:{req}");
                return LibraryGameChange<uint, uint>.Pass();
            }, priority: 0));
        using var afterHi = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.After(key, (req, rep) => trace.Add($"after-hi:{req}->{rep}"), priority: 10));
        using var afterLo = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.After(key, (req, rep) => trace.Add($"after-lo:{req}->{rep}"), priority: 0));
        using var observeHi = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.Observe(key, (req, rep) => trace.Add($"observe-hi:{req}->{rep}"), priority: 10));
        using var observeLo = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.Observe(key, (req, rep) => trace.Add($"observe-lo:{req}->{rep}"), priority: 0));
        using var over1 = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.Override(key, (req, orig) =>
            {
                trace.Add("override-loser");
                return LibraryAnswer<uint>.Accept(999u);
            }));
        using var over2 = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.Override(key, (req, orig) =>
            {
                trace.Add($"override-win:{req}");
                var first = orig.Invoke(req + 1u);
                // Replay attempt must not invoke the game original a second time.
                var second = orig.Invoke(req + 100u);
                Assert.True(first.TryGetValue(out var origVal));
                Assert.False(second.IsAccepted());
                return LibraryAnswer<uint>.Accept(origVal + 3u);
            }));

        var binding = TestMods.As(consumerA.Mod, () => consumerA.Mod.Libraries.Bind(key));

        // 1) Real game-originated invocation (input 10 -> before-hi edits to 15 -> override calls original(16) -> 32 -> returns 35)
        var frame = FakeTyped.CallTyped(LinkAt(addr), f =>
        {
            var amt = (uint)f->Gpr[0];
            seenNativeArgs.Add(amt);
            f->Rax = amt * 2u;
        }, f => f->Gpr[0] = 10u);

        Assert.Equal(35UL, frame.Rax);
        Assert.Equal(1, FakeTyped.OriginalCalls);
        Assert.Equal(1, _broker.DispatchCount);
        Assert.Equal([16u], seenNativeArgs);
        Assert.Equal(
        [
            "before-hi:10",
            "before-lo:15",
            "override-win:15",
            "after-lo:15->35",   // After runs in reverse order
            "after-hi:15->35",
            "observe-hi:15->35", // Observe runs priority descending
            "observe-lo:15->35",
        ], trace);

        trace.Clear();
        seenNativeArgs.Clear();

        // 2) Direct consumer TryCall (input 20 -> before-hi edits to 25 -> override calls original(26) -> TypedHooks.Invoke
        //    re-enters our installed detour -> passthrough consumed once -> original runs once -> 52 -> returns 55; NO double-dispatch!)
        var direct = _broker.RunAsTick(consumerA, LibraryRole.Authority, world => binding.TryCall(world, 20u));
        Assert.True(direct.Succeeded, direct.Reason);
        Assert.Equal(55u, direct.Value);
        Assert.Equal(2, FakeTyped.OriginalCalls);
        Assert.Equal(2, _broker.DispatchCount);
        Assert.Equal([26u], seenNativeArgs);
        Assert.Equal(
        [
            "before-hi:20",
            "before-lo:25",
            "override-win:25",
            "after-lo:25->55",
            "after-hi:25->55",
            "observe-hi:25->55",
            "observe-lo:25->55",
        ], trace);
    }

    // ---- 2. Ignored / Declined / Granted semantics + fault recovery + original-once ----

    [Fact]
    public void BeforeCancelSkipsOriginalAndAfterWhileRunningObserveOnBothPaths()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("frostguard");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0x20;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] * 10u,
            new SigArg("amount", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        var afterCalls = 0;
        var observed = new List<(uint Req, uint Rep)>();
        using var cancel = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req => LibraryGameChange<uint, uint>.Cancel(77u), priority: 5));
        using var after = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.After(key, (_, _) => afterCalls++));
        using var obs = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Observe(key, (req, rep) => observed.Add((req, rep))));

        // Game-originated call is skipped with reply 77; original never runs.
        var frame = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = 999u, f => f->Gpr[0] = 12u);
        Assert.Equal(77UL, frame.Rax);
        Assert.Equal(0, FakeTyped.OriginalCalls);
        Assert.Equal(0, afterCalls);
        Assert.Equal([(12u, 77u)], observed);

        // Direct call is also cancelled with reply 77; original never runs.
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));
        var direct = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 34u));
        Assert.True(direct.Succeeded);
        Assert.Equal(77u, direct.Value);
        Assert.Equal(0, FakeTyped.OriginalCalls);
        Assert.Equal(0, afterCalls);
        Assert.Equal([(12u, 77u), (34u, 77u)], observed);
    }

    [Fact]
    public void DeclinedBeforeOriginalSkipsWithConfiguredFallbackAndDeclinedAfterOriginalPreservesOriginalReturn()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("gatekeeper");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0x30;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 100u,
            new SigArg("amount", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig, declinedReturn: 404u)).Adapter!;

        // 1) Decline BEFORE calling original -> original does not run, native gets declinedReturn (404).
        using (var declineBefore = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Override(key, (_, _) => LibraryAnswer<uint>.Reject())))
        {
            var f1 = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = (uint)f->Gpr[0] + 100u, f => f->Gpr[0] = 5u);
            Assert.Equal(0, FakeTyped.OriginalCalls);
            Assert.Equal(404UL, f1.Rax);

            var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));
            var direct = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 5u));
            Assert.Equal(LibraryStatus.Rejected, direct.Status);
            Assert.Equal(LibraryOutcome.Completed, direct.Outcome);
            Assert.Equal(0, FakeTyped.OriginalCalls);
        }

        // 2) Decline AFTER calling original -> original runs ONCE, native gets original's real return (105), never re-runs.
        using (var declineAfter = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Override(key, (req, orig) =>
            {
                _ = orig.Invoke(req);
                return LibraryAnswer<uint>.Reject();
            })))
        {
            var f2 = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = (uint)f->Gpr[0] + 100u, f => f->Gpr[0] = 5u);
            Assert.Equal(1, FakeTyped.OriginalCalls);
            Assert.Equal(105UL, f2.Rax);
        }
    }

    [Fact]
    public void OverrideFaultBeforeOriginalFailsOpenWithUntouchedArgsAndFaultAfterOriginalPreservesOriginalOnce()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("buggy");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0x40;
        var seenArg = 0u;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f =>
        {
            seenArg = (uint)f->Gpr[0];
            f->Rax = seenArg * 3u;
        }, new SigArg("amount", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;

        // Before edits 10 -> 50, then Override faults BEFORE calling original -> restore untouched 10 and run original once.
        using var edit = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req => LibraryGameChange<uint, uint>.Edit(50u)));
        using (var faultBefore = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Override(key, (_, _) => throw new InvalidOperationException("boom before"))))
        {
            var f1 = FakeTyped.CallTyped(LinkAt(addr), f => { seenArg = (uint)f->Gpr[0]; f->Rax = seenArg * 3u; }, f => f->Gpr[0] = 10u);
            Assert.Equal(1, FakeTyped.OriginalCalls);
            Assert.Equal(10u, seenArg);
            Assert.Equal(30UL, f1.Rax);
        }

        // Override calls original(50) -> 150, then throws -> original ran ONCE (total 2), native gets saved 150.
        using (var faultAfter = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Override(key, (req, orig) =>
            {
                _ = orig.Invoke(req);
                throw new InvalidOperationException("boom after");
            })))
        {
            var f2 = FakeTyped.CallTyped(LinkAt(addr), f => { seenArg = (uint)f->Gpr[0]; f->Rax = seenArg * 3u; }, f => f->Gpr[0] = 10u);
            Assert.Equal(2, FakeTyped.OriginalCalls);
            Assert.Equal(50u, seenArg);
            Assert.Equal(150UL, f2.Rax);
        }
    }

    [Fact]
    public void HookOnlyContractAllowsSigInvokeNoneAndRejectsConsumerBindWhileStillHookingEngineCalls()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("observer");
        var hookOnlyKey = OrchardHarvestKey(modes: ["before", "edit", "observe"]);
        var callKey = OrchardHarvestKey(modes: ["before", "call", "observe"]);
        var addr = BaseAddress + 0x50;
        var sigNone = RegisterFunction("orchard/HookOnly", addr, SigKind.U32, SigInvoke.None, f => f->Rax = (uint)f->Gpr[0] + 1u,
            new SigArg("amount", SigKind.U32, 4));

        // Contract with "call" mode MUST reject SigInvoke.None fail-closed.
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, callKey, sigNone)));
        Assert.Empty(FakeRegistry.Live);

        // Hook-only contract SUCCEEDS with SigInvoke.None.
        var attach = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, hookOnlyKey, sigNone));
        Assert.True(attach.Ok, attach.Reason);
        using var adapter = attach.Adapter!;

        // Consumer Bind is refused because "call" is absent.
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(hookOnlyKey));
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, binding.Status);

        var observed = new List<(uint Req, uint Rep)>();
        using var edit = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(hookOnlyKey, req => LibraryGameChange<uint, uint>.Edit(req + 2u)));
        using var obs = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Observe(hookOnlyKey, (req, rep) => observed.Add((req, rep))));

        var f = FakeTyped.CallTyped(LinkAt(addr), fr => fr->Rax = (uint)fr->Gpr[0] + 1u, fr => fr->Gpr[0] = 7u);
        Assert.Equal(1, FakeTyped.OriginalCalls);
        Assert.Equal(10UL, f.Rax);
        Assert.Equal([(9u, 10u)], observed);
    }

    // ---- 3. Hosted / remote client nuance (Entry.cs:435) + thread/role/phase/query checks ----

    [Fact]
    public void RealTypedDetourEntersRunGameCallbackBetweenPreAndPostWhenIsTickThreadIsFalse()
    {
        var provider = MakePeer("orchard", side: ModSide.Both);
        var consumer = MakePeer("watcher", side: ModSide.Both);
        var key = OrchardHarvestKey(role: "client", thread: "clientTick");
        var addr = BaseAddress + 0x60;
        var sig = RegisterFunction("orchard/ClientStep", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 1u,
            new SigArg("amount", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        using var edit = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req => LibraryGameChange<uint, uint>.Edit(req + 10u)));

        // Simulate hosted/remote client stepping between Kiln Pre and Post: Game.IsTickThread is false,
        // but host's RunGameCallback verifies live session + OnWorldThread + matching Pre thread ID.
        using (FakeLibraryBroker.WithBackend(isTickThread: false, onServerWorldThread: false))
        {
            Assert.False(Game.IsTickThread);
            var frame = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = (uint)f->Gpr[0] + 1u, f => f->Gpr[0] = 5u);
            Assert.Equal(1, provider.RunCallbackCalls);
            Assert.Equal(1, FakeTyped.OriginalCalls);
            Assert.Equal(16UL, frame.Rax);
        }

        // Now simulate a genuine worker thread: host RunGameCallback rejects with WrongThread -> fails closed, original untouched.
        _broker.SetWorld(LibraryRole.Client, epoch: 1, threadId: -999, active: true);
        using (FakeLibraryBroker.WithBackend(isTickThread: false, onServerWorldThread: false))
        {
            var frame = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = (uint)f->Gpr[0] + 1u, f => f->Gpr[0] = 5u);
            Assert.Equal(2, provider.RunCallbackCalls);
            Assert.Equal(2, FakeTyped.OriginalCalls);
            Assert.Equal(6UL, frame.Rax); // untouched original (5 + 1), hook did not apply
        }
    }

    [Fact]
    public void RealTypedDetourRejectsObservationTaskScopeAndMenuHopBeforeCallingRunGameCallback()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("hooker");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0x70;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 1u,
            new SigArg("amount", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        using var cancel = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, _ => LibraryGameChange<uint, uint>.Cancel(999u)));

        // 1) InObservation rejected upfront without touching RunGameCallback
        using (FakeLibraryBroker.EnterObservation())
        {
            var f = FakeTyped.CallTyped(LinkAt(addr), fr => fr->Rax = (uint)fr->Gpr[0] + 1u, fr => fr->Gpr[0] = 4u);
            Assert.Equal(0, provider.RunCallbackCalls);
            Assert.Equal(5UL, f.Rax);
        }

        // 2) TaskExecutionScope on pool worker rejected upfront without touching RunGameCallback
        using (FakeLibraryBroker.EnterTaskScope(provider.Mod, onTick: false, WorldKind.Server))
        {
            var f = FakeTyped.CallTyped(LinkAt(addr), fr => fr->Rax = (uint)fr->Gpr[0] + 1u, fr => fr->Gpr[0] = 4u);
            Assert.Equal(0, provider.RunCallbackCalls);
            Assert.Equal(5UL, f.Rax);
        }

        // 3) TaskExecutionScope menu hop (WorldKind.Menu) rejected upfront without touching RunGameCallback
        using (FakeLibraryBroker.EnterTaskScope(provider.Mod, onTick: true, WorldKind.Menu))
        {
            var f = FakeTyped.CallTyped(LinkAt(addr), fr => fr->Rax = (uint)fr->Gpr[0] + 1u, fr => fr->Gpr[0] = 4u);
            Assert.Equal(0, provider.RunCallbackCalls);
            Assert.Equal(5UL, f.Rax);
        }

        // 4) Query non-escalation: nested inside a read-only query, mutation game function returns EffectViolation -> ignored.
        var prevRo = LibraryExecution.ReadOnly;
        LibraryExecution.ReadOnly = true;
        try
        {
            var f = FakeTyped.CallTyped(LinkAt(addr), fr => fr->Rax = (uint)fr->Gpr[0] + 1u, fr => fr->Gpr[0] = 4u);
            Assert.Equal(1, provider.RunCallbackCalls);
            Assert.Equal(5UL, f.Rax); // original ran untouched; cancel hook did not execute
        }
        finally { LibraryExecution.ReadOnly = prevRo; }
    }

    // ---- 4. All 11 portable scalars + 6-arg ValueTuple with stack masking + non-finite float rejection ----

    [Fact]
    public void SupportsMultiArgValueTupleWithStackMaskingAndFloatsOnBothPaths()
    {
        var provider = MakePeer("mathlib");
        var consumer = MakePeer("caller");
        var contract = ContractJson(
            "mathlib:api.mix",
            input: "{\"fields\":[{\"name\":\"a\",\"type\":\"i64\"},{\"name\":\"b\",\"type\":\"f32\"},{\"name\":\"c\",\"type\":\"f64\"},{\"name\":\"d\",\"type\":\"i32\"},{\"name\":\"e\",\"type\":\"f32\"},{\"name\":\"f\",\"type\":\"u8\"}]}",
            output: "\"f32\"");
        var key = new LibraryGameFunction<(long, float, double, int, float, byte), float>("mathlib:api.mix", contract);
        var addr = BaseAddress + 0x80;

        static void MixNative(HooksNative.CallFrame* f)
        {
            var sum = (long)f->Gpr[0] + *(float*)&f->Xmm[16] + *(double*)&f->Xmm[32] + (int)f->Gpr[3] +
                      *(float*)&f->Stack[0] + (byte)f->Stack[1];
            *(float*)f->Xmm0R = (float)sum;
        }

        var sig = RegisterFunction(
            "mathlib/Mix",
            addr,
            SigKind.F32,
            SigInvoke.Any,
            MixNative,
            new SigArg("a", SigKind.S64, 8),
            new SigArg("b", SigKind.F32, 4),
            new SigArg("c", SigKind.F64, 8),
            new SigArg("d", SigKind.S32, 4),
            new SigArg("e", SigKind.F32, 4),
            new SigArg("f", SigKind.U8, 1));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        using var edit = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req =>
                LibraryGameChange<(long, float, double, int, float, byte), float>.Edit((req.Item1, req.Item2, req.Item3, req.Item4, req.Item5, (byte)(req.Item6 + 1)))));

        // Engine call with garbage in upper bytes of stack u8 slot (0x11e8f3300 + 100) -> masked to 100, Before edits to 101.
        var fEngine = FakeTyped.CallTyped(LinkAt(addr), MixNative, f =>
        {
            f->Gpr[0] = 7;
            *(float*)&f->Xmm[16] = 1.5f;
            *(double*)&f->Xmm[32] = 2.25;
            f->Gpr[3] = unchecked((ulong)(long)-4);
            *(float*)&f->Stack[0] = 0.25f;
            f->Stack[1] = 0x11e8f3300UL + 100UL;
        });
        Assert.Equal(7 + 1.5f + 2.25f - 4 + 0.25f + 101, *(float*)fEngine.Xmm0R);
        Assert.Equal(1, FakeTyped.OriginalCalls);

        // Direct call through consumer TryCall (passthrough prevents double-dispatch).
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));
        var direct = _broker.RunAsTick(consumer, LibraryRole.Authority,
            world => binding.TryCall(world, (10L, 0.5f, 1.5, -2, 0.5f, (byte)9)));
        Assert.True(direct.Succeeded);
        Assert.Equal(10 + 0.5f + 1.5f - 2 + 0.5f + 10, direct.Value);
        Assert.Equal(2, FakeTyped.OriginalCalls);

        // Incoming NaN on engine call fails closed: Before never sees NaN and original runs untouched.
        var beforeCallsBeforeNan = _broker.DispatchCount;
        var fNan = FakeTyped.CallTyped(LinkAt(addr), MixNative, f =>
        {
            f->Gpr[0] = 1;
            *(float*)&f->Xmm[16] = float.NaN;
            *(double*)&f->Xmm[32] = 1.0;
            f->Gpr[3] = 1;
            *(float*)&f->Stack[0] = 1.0f;
            f->Stack[1] = 1;
        });
        Assert.Equal(beforeCallsBeforeNan, _broker.DispatchCount);
        Assert.True(float.IsNaN(*(float*)fNan.Xmm0R));
    }

    [Fact]
    public void SupportsBooleanAndNarrowSignedUnsignedScalars()
    {
        var provider = MakePeer("scalars");
        var consumer = MakePeer("tester");

        // bool(sbyte, ushort) -> bool
        var contract = ContractJson(
            "scalars:api.check",
            input: "{\"fields\":[{\"name\":\"delta\",\"type\":\"i8\"},{\"name\":\"limit\",\"type\":\"u16\"}]}",
            output: "\"bool\"");
        var key = new LibraryGameFunction<(sbyte, ushort), bool>("scalars:api.check", contract);
        var addr = BaseAddress + 0x90;

        static void CheckNative(HooksNative.CallFrame* f)
        {
            var d = unchecked((sbyte)f->Gpr[0]);
            var lim = unchecked((ushort)f->Gpr[1]);
            f->Rax = (d < 0 && lim > 10) ? 1UL : 0UL;
        }

        var sig = RegisterFunction("scalars/Check", addr, SigKind.Bool, SigInvoke.Tick, CheckNative,
            new SigArg("delta", SigKind.S8, 1), new SigArg("limit", SigKind.U16, 2));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));

        var direct = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, ((sbyte)-5, (ushort)20)));
        Assert.True(direct.Succeeded);
        Assert.True(direct.Value);

        var engine = FakeTyped.CallTyped(LinkAt(addr), CheckNative, f =>
        {
            f->Gpr[0] = 0xAAAA_AAAA_AAAA_00FBUL; // low byte 0xFB = -5
            f->Gpr[1] = 0xBBBB_BBBB_BBBB_0014UL; // low ushort 0x0014 = 20
        });
        Assert.Equal(1UL, engine.Rax);
    }

    // ---- 5. Unsupported types, core/foreign descriptors, borrowed grants, and bad contracts fail closed ----

    [Fact]
    public void UnsupportedTypesCoreForeignSymbolsAndBorrowedGrantsFailClosed()
    {
        var provider = MakePeer("orchard");
        var other = MakePeer("foreign");
        var clientOnly = MakePeer("hudmod", side: ModSide.Client);
        var key = OrchardHarvestKey();

        // Pointer arg -> NotSupportedException
        var ptrArg = new SigDescriptor("orchard/PtrArg", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("p", SigKind.Ptr, 8));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, ptrArg)));

        // Pointer return -> NotSupportedException
        var ptrRet = new SigDescriptor("orchard/PtrRet", SigKind.Ptr, 8, false, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, ptrRet)));

        // ByVal struct arg -> NotSupportedException
        var byValArg = new SigDescriptor("orchard/ByVal", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("s", SigKind.ByVal, 16));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, byValArg)));

        // Sret / Struct return -> NotSupportedException
        var sret = new SigDescriptor("orchard/Sret", SigKind.Struct, 8, true, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sret)));

        // Void return -> NotSupportedException
        var voidRet = new SigDescriptor("orchard/Void", SigKind.Void, 0, false, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, voidRet)));

        // 0 args or 8 args -> NotSupportedException
        var zeroArgs = new SigDescriptor("orchard/Zero", SigKind.U32, 4, false, SigInvoke.Tick);
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, zeroArgs)));
        var eightArgs = new SigDescriptor("orchard/Eight", SigKind.U32, 4, false, SigInvoke.Tick,
            Enumerable.Range(0, 8).Select(i => new SigArg($"a{i}", SigKind.U32, 4)).ToArray());
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, eightArgs)));

        // Non-portable CLR type (nint) -> NotSupportedException
        var validSig = new SigDescriptor("orchard/Valid", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        var nintKey = new LibraryGameFunction<nint, uint>("orchard:api.harvest", ContractJson("orchard:api.harvest"));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, nintKey, validSig)));

        // String atom cannot map directly to SigDescriptor -> NotSupportedException
        var strKey = new LibraryGameFunction<string, uint>("orchard:api.named", ContractJson("orchard:api.named", input: "{\"maxBytes\":32,\"type\":\"text\"}"));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, strKey, validSig)));

        // Non-finite declinedReturn -> ArgumentOutOfRangeException
        var f32Key = new LibraryGameFunction<float, float>("orchard:api.rate", ContractJson("orchard:api.rate", input: "\"f32\"", output: "\"f32\""));
        var f32Sig = new SigDescriptor("orchard/Rate", SigKind.F32, 4, false, SigInvoke.Tick, new SigArg("x", SigKind.F32, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, f32Key, f32Sig, declinedReturn: float.NaN)));

        // Core symbol ("items/GetItemVolume" or "weather/SampleAt") -> ArgumentException
        var coreSig = new SigDescriptor("weather/SampleAt", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, coreSig)));

        // Foreign mod symbol ("foreign/Harvest") -> ArgumentException
        var foreignSig = new SigDescriptor("foreign/Harvest", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, foreignSig)));

        // Foreign key ("foreign:api.harvest") -> ArgumentException
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, OrchardHarvestKey(owner: "foreign"), validSig)));

        // Borrowed ModLibraries (provider calling with other's ModLibraries) -> InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(other.Mod.Libraries, key, validSig)));

        // Client-only mod declaring authority function -> ArgumentException
        var clientAuthKey = OrchardHarvestKey(owner: "hudmod", role: "authority", thread: "serverTick");
        var hudSig = new SigDescriptor("hudmod/Fn", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("x", SigKind.U32, 4));
        Assert.Throws<ArgumentException>(() => TestMods.As(clientOnly.Mod, () =>
            LibraryGameAdapter.Attach(clientOnly.Mod.Libraries, clientAuthKey, hudSig)));

        // Cancel without before in contract JSON -> ArgumentException
        var badModesKey = OrchardHarvestKey(modes: ["call", "cancel"]);
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, badModesKey, validSig)));

        Assert.Empty(FakeRegistry.Live);
    }

    // ---- 6. Nested/recursive calls, compacting GC stress, pending/refusal, and unload/drain ----

    [Fact]
    public void NestedDistinctAdaptersRecursiveOriginalAndCompactingGcRemainSafe()
    {
        var modA = MakePeer("alpha");
        var modB = MakePeer("beta");
        var keyA = OrchardHarvestKey(owner: "alpha");
        var keyB = OrchardHarvestKey(owner: "beta");
        var addrA = BaseAddress + 0xA0;
        var addrB = BaseAddress + 0xB0;

        var sigB = RegisterFunction("beta/Harvest", addrB, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 1000u,
            new SigArg("amount", SigKind.U32, 4));
        using var adapterB = TestMods.As(modB.Mod, () => LibraryGameAdapter.Attach(modB.Mod.Libraries, keyB, sigB)).Adapter!;
        var bindB = TestMods.As(modA.Mod, () => modA.Mod.Libraries.Bind(keyB));

        // Alpha's native body recursively triggers alpha's detour once to test Reentrant fail-open.
        var depth = 0;
        FakeTyped.Function alphaBody = null!;
        alphaBody = f =>
        {
            var x = (uint)f->Gpr[0];
            if (depth == 0)
            {
                depth++;
                try
                {
                    var nested = FakeTyped.CallTyped(LinkAt(addrA), alphaBody, nf => nf->Gpr[0] = x + 1u);
                    f->Rax = nested.Rax + x;
                }
                finally { depth--; }
            }
            else
            {
                f->Rax = x * 2u;
            }
        };
        var sigA = RegisterFunction("alpha/Harvest", addrA, SigKind.U32, SigInvoke.Tick, alphaBody,
            new SigArg("amount", SigKind.U32, 4));
        using var adapterA = TestMods.As(modA.Mod, () => LibraryGameAdapter.Attach(modA.Mod.Libraries, keyA, sigA)).Adapter!;

        // Consumer override on alpha triggers compacting GC AND calls beta directly before calling alpha's original.
        using var ovA = TestMods.As(modA.Mod, () =>
            modA.Mod.Libraries.Override(keyA, (req, orig) =>
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                var bRes = bindB.TryCall(modA.Mod.Libraries.World, req);
                Assert.True(bRes.Succeeded);
                var aOrig = orig.Invoke(req);
                Assert.True(aOrig.TryGetValue(out var aVal));
                return LibraryAnswer<uint>.Accept(aVal + bRes.Value);
            }));

        // Engine call alpha(5):
        //   beta(5) -> 1005
        //   alpha original(5) -> recursive alpha(6) hits Reentrant -> fails open -> 12 -> + 5 = 17
        //   total = 17 + 1005 = 1022
        var result = FakeTyped.CallTyped(LinkAt(addrA), alphaBody, f => f->Gpr[0] = 5u);
        Assert.Equal(1022UL, result.Rax);
        Assert.Equal(2, _broker.DispatchCount); // 1 for alpha (recursive hit Reentrant before incrementing), 1 for beta
    }

    [Fact]
    public void PendingInstallRefusalAndDefineFailureLeaveNoLeakedHooks()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("caller");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0xC0;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 1u,
            new SigArg("amount", SigKind.U32, 4));

        // 1) Immediate TypedHooks refusal -> Attach returns Ok=false, DefineGameAdapter not called.
        FakeTyped.Refuse = HooksNative.SigMismatch;
        FakeTyped.RefusalText = "descriptor mismatch";
        var refused = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig));
        Assert.False(refused.Ok);
        Assert.Contains("mismatch", refused.Reason);
        Assert.Null(refused.Adapter);
        Assert.Equal(0, provider.DefineAdapterCalls);
        Assert.Empty(FakeRegistry.Live);

        // 2) Exception in DefineGameAdapter cleans up the just-installed hook cleanly.
        FakeTyped.Refuse = 0;
        _broker.ThrowOnDefineAdapter = new InvalidOperationException("define rejected");
        Assert.Throws<InvalidOperationException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)));
        Assert.Empty(FakeRegistry.Live);
        _broker.ThrowOnDefineAdapter = null;

        // 3) Pending install -> direct call still works while pending; if late install is refused, direct call fails closed.
        FakeTyped.InstallReady = 0;
        var pending = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig));
        Assert.True(pending.Ok);
        Assert.True(pending.Pending);
        using var adapter = pending.Adapter!;

        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));
        var whilePending = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 9u));
        Assert.True(whilePending.Succeeded);
        Assert.Equal(10u, whilePending.Value);

        // Now safe tick arrives and refuses the pending hook -> adapter enters Refused and direct calls fail closed.
        FakeTyped.InstallReady = 1;
        FakeTyped.Refuse = HooksNative.SigMismatch;
        FakeTyped.RefusalText = "changed on build";
        TestMods.DrainPending(provider.Mod);
        Assert.Equal(HookRegistrationState.Refused, adapter.HookState);
        Assert.Contains("changed on build", adapter.HookReason);

        var afterRefusal = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 9u));
        Assert.Equal(LibraryStatus.Rejected, afterRefusal.Status);
    }

    [Fact]
    public void UnloadWaitsForInFlightDetourAndClosesAdmissionCleanly()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("blocker");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0xD0;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 1u,
            new SigArg("amount", SigKind.U32, 4));

        var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hookCalls = 0;

        using var before = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req =>
            {
                Interlocked.Increment(ref hookCalls);
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return LibraryGameChange<uint, uint>.Edit(req + 10u);
            }));

        var link = LinkAt(addr);
        var worker = new Thread(() =>
        {
            _broker.SetWorld(LibraryRole.Authority, epoch: 1, threadId: Environment.CurrentManagedThreadId, active: true);
            FakeTyped.CallTyped(link, f => f->Rax = (uint)f->Gpr[0] + 1u, f => f->Gpr[0] = 5u);
        });
        worker.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Contains("1 call(s)", TestMods.BeginUnload(provider.Mod));
            Assert.Equal(HookRegistrationState.Removed, adapter.HookState);
            Assert.Equal(LibraryStatus.StaleGeneration, adapter.Status);
            Assert.Empty(FakeRegistry.Live);
            Assert.Contains("kiln.hooks", TestMods.UnloadWaitsFor(provider.Mod));

            // Even if native still holds the old link, further calls pass through without entering library hooks.
            var afterClose = FakeTyped.CallTyped(link, f => f->Rax = (uint)f->Gpr[0] + 1u, f => f->Gpr[0] = 5u);
            Assert.Equal(6UL, afterClose.Rax);
            Assert.Equal(1, Volatile.Read(ref hookCalls));

            release.Set();
            Assert.True(worker.Join(5000));
            Assert.Null(TestMods.UnloadWaitsFor(provider.Mod));

            // Owner Dispatch after close returns StaleGeneration; Dispose is idempotent.
            var stale = _broker.RunAsTick(provider, LibraryRole.Authority, world => adapter.Dispatch(world, 1u));
            Assert.Equal(LibraryStatus.StaleGeneration, stale.Status);
            adapter.Dispose();
            adapter.Dispose();
        }
        finally
        {
            release.Set();
            worker.Join(10000);
        }
    }

    // ---- 7. Synthetic normal game callback bridge (LibraryGameBridge) ----

    [Fact]
    public void BridgeHandlesGameAndDirectCallsWithoutDoubleDispatchAndPreservesOutcomesAndThreadChecks()
    {
        var provider = MakePeer("orchard", side: ModSide.Both);
        var consumer = MakePeer("harvester", side: ModSide.Both);
        var key = OrchardHarvestKey();
        var originalCalls = 0;

        LibraryGameBridge<uint, uint>? bridge = null;
        uint RealGameOperation(uint amount)
        {
            originalCalls++;
            return amount * 4u;
        }
        uint GameCallbackEntry(uint amount)
        {
            var outcome = bridge!.DispatchFromGame(amount, req => LibraryAnswer<uint>.Accept(RealGameOperation(req)));
            return outcome.Disposition switch
            {
                LibraryGameDisposition.Granted => outcome.Value,
                LibraryGameDisposition.Declined => outcome.TryGetOriginalValue(out var orig) ? orig : 0u,
                _ => outcome.TryGetOriginalValue(out var orig) ? orig : RealGameOperation(amount),
            };
        }

        // Direct original calls through the same game callback entry point (mirroring a hooked engine call) ->
        // passthrough prevents double-dispatch!
        bridge = TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, key, directOriginal: req => LibraryAnswer<uint>.Accept(GameCallbackEntry(req))));

        using var edit = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req => LibraryGameChange<uint, uint>.Edit(req + 2u)));
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));

        // 1) Game-originated callback: 3 -> Before edits to 5 -> original(5) = 20
        var fromGame = TestMods.As(provider.Mod, () => GameCallbackEntry(3u));
        Assert.Equal(20u, fromGame);
        Assert.Equal(1, originalCalls);
        Assert.Equal(1, _broker.DispatchCount);

        // 2) Direct consumer TryCall: 10 -> Before edits to 12 -> directOriginal -> GameCallbackEntry(12)
        //    -> passthrough runs original(12) = 48 ONCE without re-entering Before/Dispatch!
        var direct = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 10u));
        Assert.True(direct.Succeeded);
        Assert.Equal(48u, direct.Value);
        Assert.Equal(2, originalCalls);
        Assert.Equal(2, _broker.DispatchCount);

        // 3) Manual DispatchFromGame keeps strict upfront IsEligibleThread checks (rejects IsTickThread=false & non-server thread for Authority).
        var beforeCalls = provider.RunCallbackCalls;
        using (FakeLibraryBroker.WithBackend(isTickThread: false, onServerWorldThread: false))
        {
            var offTick = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(7u, req => LibraryAnswer<uint>.Accept(req)));
            Assert.True(offTick.Ignored);
            Assert.Equal(LibraryStatus.WrongThread, offTick.Status);
            Assert.False(offTick.OriginalInvoked);
            Assert.Equal(beforeCalls, provider.RunCallbackCalls);
        }
        using (FakeLibraryBroker.WithBackend(isTickThread: true, onServerWorldThread: false))
        {
            var notServer = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(7u, req => LibraryAnswer<uint>.Accept(req)));
            Assert.True(notServer.Ignored);
            Assert.Equal(LibraryStatus.WrongThread, notServer.Status);
            Assert.Equal(beforeCalls, provider.RunCallbackCalls);
        }

        // 4) Other mod cannot call provider's bridge directly.
        var stolen = TestMods.As(consumer.Mod, () => bridge.DispatchFromGame(7u, req => LibraryAnswer<uint>.Accept(req)));
        Assert.True(stolen.Ignored);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, stolen.Status);

        // 5) Declined after original ran exposes OriginalAnswer via TryGetOriginalValue cleanly.
        using (TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Override(key, (req, orig) =>
        {
            _ = orig.Invoke(req);
            return LibraryAnswer<uint>.Reject();
        })))
        {
            var declined = TestMods.As(provider.Mod, () =>
                bridge.DispatchFromGame(3u, req => LibraryAnswer<uint>.Accept(RealGameOperation(req))));
            Assert.True(declined.Declined);
            Assert.True(declined.OriginalInvoked);
            Assert.True(declined.TryGetOriginalValue(out var origVal));
            Assert.Equal(20u, origVal);
            Assert.False(declined.TryGetValue(out _));
        }

        // 6) Multicast callback rejected fail-closed.
        Func<uint, LibraryAnswer<uint>> multi = req => LibraryAnswer<uint>.Accept(req);
        multi += req => LibraryAnswer<uint>.Accept(req);
        var badCb = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(1u, multi));
        Assert.True(badCb.Ignored);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, badCb.Status);

        bridge.Dispose();
        var afterDispose = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(1u, req => LibraryAnswer<uint>.Accept(req)));
        Assert.True(afterDispose.Ignored);
        Assert.Equal(LibraryStatus.StaleGeneration, afterDispose.Status);
    }

    [Fact]
    public void BridgeSupportsClientPortableRecordsAndRejectsNonPortableTypesAndMissingDirectOriginal()
    {
        var provider = MakePeer("orchard", side: ModSide.Client);
        var consumer = MakePeer("bannermod", side: ModSide.Client);
        var contract = ContractJson(
            "orchard:hud.banner",
            input: "{\"fields\":[{\"maxBytes\":64,\"name\":\"label\",\"type\":\"text\"},{\"name\":\"count\",\"type\":\"u32\"}]}",
            output: "\"bool\"",
            role: "client",
            thread: "clientTick",
            effect: "query",
            units: "bannerShown",
            modes: ["before", "edit", "observe"]);
        var key = new LibraryGameFunction<(string, uint), bool>("orchard:hud.banner", contract);

        // Hook-only bridge permits directOriginal: null.
        using var bridge = TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, key, directOriginal: null));

        var observed = new List<(string Label, uint Count, bool Shown)>();
        using var edit = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Before(key, req =>
                LibraryGameChange<(string, uint), bool>.Edit((req.Item1 + "!", req.Item2 + 1u))));
        using var obs = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Observe(key, (req, rep) => observed.Add((req.Item1, req.Item2, rep))));

        // Client role works when IsTickThread=true and OnServerWorldThread=false (joined client).
        using (FakeLibraryBroker.WithBackend(isTickThread: true, onServerWorldThread: false))
        {
            var outcome = TestMods.As(provider.Mod, () =>
                bridge.DispatchFromGame(("Harvest", 3u), req => LibraryAnswer<bool>.Accept(req.Item2 > 0)));
            Assert.True(outcome.Granted);
            Assert.True(outcome.OriginalInvoked);
            Assert.True(outcome.Value);
            Assert.Equal([("Harvest!", 4u, true)], observed);
        }

        // Contract with "call" mode requires directOriginal.
        var callKey = OrchardHarvestKey(owner: "orchard", role: "client", thread: "clientTick");
        Assert.Throws<ArgumentNullException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, callKey, directOriginal: null)));

        // Non-portable CLR type (nint) fails closed on Create as well.
        var badKey = new LibraryGameFunction<nint, uint>("orchard:api.bad", ContractJson("orchard:api.bad", role: "client", thread: "clientTick"));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, badKey, directOriginal: _ => LibraryAnswer<uint>.Accept(0u))));
    }

    // ---- 8. Remaining scalar types (7-arg max arity), unavailable direct invoke, NaN return, fault isolation & ownership ----

    [Fact]
    public void SupportsSevenArgMaxArityCoveringAllRemainingScalarTypesOnBothPaths()
    {
        var provider = MakePeer("allkinds");
        var consumer = MakePeer("caller");
        var contract = ContractJson(
            "allkinds:api.seven",
            input: "{\"fields\":[" +
                   "{\"name\":\"a\",\"type\":\"i8\"}," +
                   "{\"name\":\"b\",\"type\":\"u8\"}," +
                   "{\"name\":\"c\",\"type\":\"i16\"}," +
                   "{\"name\":\"d\",\"type\":\"u16\"}," +
                   "{\"name\":\"e\",\"type\":\"i32\"}," +
                   "{\"name\":\"f\",\"type\":\"u64\"}," +
                   "{\"name\":\"g\",\"type\":\"f64\"}]}",
            output: "\"f64\"");
        var key = new LibraryGameFunction<(sbyte, byte, short, ushort, int, ulong, double), double>("allkinds:api.seven", contract);
        var addr = BaseAddress + 0xE0;

        static void SevenNative(HooksNative.CallFrame* f)
        {
            double sum = unchecked((sbyte)f->Gpr[0]) +
                         unchecked((byte)f->Gpr[1]) +
                         unchecked((short)f->Gpr[2]) +
                         unchecked((ushort)f->Gpr[3]) +
                         unchecked((int)f->Stack[0]) +
                         (double)f->Stack[1] +
                         *(double*)&f->Stack[2];
            *(double*)f->Xmm0R = sum;
        }

        var sig = RegisterFunction(
            "allkinds/Seven",
            addr,
            SigKind.F64,
            SigInvoke.Tick,
            SevenNative,
            new SigArg("a", SigKind.S8, 1),
            new SigArg("b", SigKind.U8, 1),
            new SigArg("c", SigKind.S16, 2),
            new SigArg("d", SigKind.U16, 2),
            new SigArg("e", SigKind.S32, 4),
            new SigArg("f", SigKind.U64, 8),
            new SigArg("g", SigKind.F64, 8));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));

        var direct = _broker.RunAsTick(consumer, LibraryRole.Authority,
            world => binding.TryCall(world, ((sbyte)-3, (byte)4, (short)-50, (ushort)60, -100, 200UL, 1.25)));
        Assert.True(direct.Succeeded);
        Assert.Equal(-3 + 4 - 50 + 60 - 100 + 200 + 1.25, direct.Value);
        Assert.Equal(1, FakeTyped.OriginalCalls);

        var engine = FakeTyped.CallTyped(LinkAt(addr), SevenNative, f =>
        {
            f->Gpr[0] = unchecked((ulong)(long)-3);
            f->Gpr[1] = 0xFF00UL | 4UL;
            f->Gpr[2] = unchecked((ulong)(long)-50);
            f->Gpr[3] = 0xAAAA0000UL | 60UL;
            f->Stack[0] = unchecked((ulong)(long)-100);
            f->Stack[1] = 200UL;
            *(double*)&f->Stack[2] = 1.25;
        });
        Assert.Equal(-3 + 4 - 50 + 60 - 100 + 200 + 1.25, *(double*)engine.Xmm0R);
        Assert.Equal(2, FakeTyped.OriginalCalls);
    }

    [Fact]
    public void UnavailableDirectInvokeAndNonFiniteOriginalReturnFailClosedWithoutPermanentFault()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("caller");
        var f32Contract = ContractJson("orchard:api.rate", input: "\"f32\"", output: "\"f32\"");
        var key = new LibraryGameFunction<float, float>("orchard:api.rate", f32Contract);
        var addr = BaseAddress + 0xF0;
        var returnNan = false;

        void RateNative(HooksNative.CallFrame* f)
        {
            *(float*)f->Xmm0R = returnNan ? float.NaN : *(float*)&f->Xmm[0] * 2.0f;
        }

        var sig = RegisterFunction("orchard/Rate", addr, SigKind.F32, SigInvoke.Tick, RateNative,
            new SigArg("rate", SigKind.F32, 4));
        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));

        var observed = new List<float>();
        using var obs = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Observe(key, (_, rep) => observed.Add(rep)));

        // 1) SigRowOn=false -> TypedHooks.Invoke throws KilnUnavailableException -> adapter declines cleanly without faulting member.
        TypedHooks.SigRowOn = _ => false;
        var unavail = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 2.5f));
        Assert.Equal(LibraryStatus.Rejected, unavail.Status);
        Assert.Equal(0, FakeTyped.OriginalCalls);
        Assert.Empty(_broker.Faults);

        // 2) Once SigRowOn recovers, direct calls succeed again.
        TypedHooks.SigRowOn = _ => true;
        var ok = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 2.5f));
        Assert.True(ok.Succeeded);
        Assert.Equal(5.0f, ok.Value);
        Assert.Equal(1, FakeTyped.OriginalCalls);
        Assert.Equal([5.0f], observed);

        // 3) Original returns NaN on direct call -> rejected cleanly, Observe never sees NaN.
        returnNan = true;
        var nanDirect = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 2.5f));
        Assert.Equal(LibraryStatus.Rejected, nanDirect.Status);
        Assert.Equal(2, FakeTyped.OriginalCalls);
        Assert.Equal([5.0f], observed);

        // 4) Original returns NaN on engine call -> original ran ONCE (total 3), raw NaN preserved, Observe never sees NaN.
        var nanEngine = FakeTyped.CallTyped(LinkAt(addr), RateNative, f => *(float*)&f->Xmm[0] = 2.5f);
        Assert.Equal(3, FakeTyped.OriginalCalls);
        Assert.True(float.IsNaN(*(float*)nanEngine.Xmm0R));
        Assert.Equal([5.0f], observed);
    }

    [Fact]
    public void ConsumerObserverFaultsAreIsolatedAndOwnerDispatchBlocksForeignModAndNullableSigDescriptor()
    {
        var provider = MakePeer("orchard");
        var consumerA = MakePeer("modA");
        var consumerB = MakePeer("modB");
        var key = OrchardHarvestKey(modes: ["after", "before", "edit", "observe"]);
        var addr = BaseAddress + 0x100;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.None, f => f->Rax = (uint)f->Gpr[0] + 10u,
            new SigArg("amount", SigKind.U32, 4));

        // Nullable scalar atom in contract is rejected fail-closed on direct SigDescriptor Attach.
        var nullableKey = new LibraryGameFunction<uint, uint>(
            "orchard:api.opt",
            ContractJson("orchard:api.opt", input: "{\"nullable\":true,\"type\":\"u32\"}", output: "\"u32\"", modes: ["before", "observe"]));
        Assert.Throws<NotSupportedException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, nullableKey, sig)));
        var nullableClrKey = new LibraryGameFunction<uint?, uint>(
            "orchard:api.opt2",
            ContractJson("orchard:api.opt2", input: "{\"nullable\":true,\"type\":\"u32\"}", output: "\"u32\"", modes: ["before", "observe"]));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Attach(provider.Mod.Libraries, nullableClrKey, sig)));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;

        var seenAfter = new List<uint>();
        var seenObserve = new List<uint>();
        using var badBefore = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.Before(key, _ => throw new InvalidOperationException("bad before"), priority: 10));
        using var goodBefore = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.Before(key, req => LibraryGameChange<uint, uint>.Edit(req + 1u), priority: 0));
        using var badAfter = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.After(key, (_, _) => throw new InvalidOperationException("bad after"), priority: 0));
        using var goodAfter = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.After(key, (_, rep) => seenAfter.Add(rep), priority: 10));
        using var badObs = TestMods.As(consumerA.Mod, () =>
            consumerA.Mod.Libraries.Observe(key, (_, _) => throw new InvalidOperationException("bad observe"), priority: 10));
        using var goodObs = TestMods.As(consumerB.Mod, () =>
            consumerB.Mod.Libraries.Observe(key, (_, rep) => seenObserve.Add(rep), priority: 0));

        // Engine call still succeeds despite consumerA faulting in Before/After/Observe; consumerB runs in every phase.
        var engine = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = (uint)f->Gpr[0] + 10u, f => f->Gpr[0] = 5u);
        Assert.Equal(16UL, engine.Rax);
        Assert.Equal(1, FakeTyped.OriginalCalls);
        Assert.Equal([16u], seenAfter);
        Assert.Equal([16u], seenObserve);
        Assert.Equal(3, _broker.Faults.Count(f => f.Owner == "modA"));

        // Foreign mod cannot invoke adapter.Dispatch directly.
        var stolen = _broker.RunAsTick(consumerB, LibraryRole.Authority, world => adapter.Dispatch(world, 5u));
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, stolen.Status);

        // Provider calling Create with multicast directOriginal fails closed.
        Func<uint, LibraryAnswer<uint>> multi = x => LibraryAnswer<uint>.Accept(x);
        multi += x => LibraryAnswer<uint>.Accept(x);
        var callKey = OrchardHarvestKey(owner: "orchard", modes: ["before", "call", "observe"]);
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, callKey, directOriginal: multi)));
    }

    [Fact]
    public void CollectibleModDelegateOwnershipIsVerifiedForCreateAndDispatchFromGame()
    {
        var provider = MakePeer("orchard");
        var foreign = MakePeer("foreign");
        var key = OrchardHarvestKey();
        var alcs = new List<AssemblyLoadContext>();

        (Assembly Assembly, Func<uint, LibraryAnswer<uint>> Callback) BuildCollectibleCallback(string asmName)
        {
            var ab = new PersistedAssemblyBuilder(new AssemblyName(asmName), typeof(object).Assembly);
            var mb = ab.DefineDynamicModule("Main");
            var tb = mb.DefineType("Callbacks", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var method = tb.DefineMethod(
                "Handle",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(LibraryAnswer<uint>),
                [typeof(uint)]);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(LibraryAnswer<uint>).GetMethod(nameof(LibraryAnswer<uint>.Accept))!);
            il.Emit(OpCodes.Ret);
            tb.CreateType();
            using var pe = new MemoryStream();
            ab.Save(pe);
            pe.Position = 0;
            var alc = new AssemblyLoadContext(asmName, isCollectible: true);
            alcs.Add(alc);
            var loaded = alc.LoadFromStream(pe);
            Assert.True(AssemblyLoadContext.GetLoadContext(loaded)?.IsCollectible);
            var del = loaded.GetType("Callbacks")!.GetMethod("Handle")!.CreateDelegate<Func<uint, LibraryAnswer<uint>>>();
            return (loaded, del);
        }

        try
        {
            var (foreignAsm, foreignCb) = BuildCollectibleCallback("ForeignCollectibleMod");
            ModContext.Remember(foreignAsm, foreign.Mod);
            var (_, unregisteredCb) = BuildCollectibleCallback("UnregisteredCollectibleMod");
            var (ownAsm, ownCb) = BuildCollectibleCallback("OrchardCollectibleMod");
            ModContext.Remember(ownAsm, provider.Mod);

            // Foreign collectible mod callback rejected on Create.
            Assert.Throws<InvalidOperationException>(() => TestMods.As(provider.Mod, () =>
                LibraryGameAdapter.Create(provider.Mod.Libraries, key, directOriginal: foreignCb)));

            // Unregistered/retired collectible ALC callback rejected on Create.
            Assert.Throws<InvalidOperationException>(() => TestMods.As(provider.Mod, () =>
                LibraryGameAdapter.Create(provider.Mod.Libraries, key, directOriginal: unregisteredCb)));

            // Owning collectible mod callback succeeds on Create.
            using var bridge = TestMods.As(provider.Mod, () =>
                LibraryGameAdapter.Create(provider.Mod.Libraries, key, directOriginal: ownCb));

            // Foreign and unregistered collectible callbacks rejected on DispatchFromGame.
            var foreignOutcome = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(5u, foreignCb));
            Assert.True(foreignOutcome.Ignored);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, foreignOutcome.Status);

            var unregisteredOutcome = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(5u, unregisteredCb));
            Assert.True(unregisteredOutcome.Ignored);
            Assert.Equal(LibraryStatus.UnauthorizedOrigin, unregisteredOutcome.Status);

            // Owning collectible callback succeeds on DispatchFromGame.
            var ownOutcome = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(5u, ownCb));
            Assert.True(ownOutcome.Granted);
            Assert.True(ownOutcome.OriginalInvoked);
            Assert.Equal(5u, ownOutcome.Value);
        }
        finally
        {
            foreach (var alc in alcs) alc.Unload();
        }
    }

    // ---- 9. Review regressions: exception safety, availability, full shape validation, once-only throw, cleanup & 0-alloc ----

    [Fact]
    public void DirectInvokeInvalidOperationExceptionFailsClosedWithoutFaultingMember()
    {
        var provider = MakePeer("orchard", side: ModSide.Both);
        var consumer = MakePeer("caller", side: ModSide.Both);
        var key = OrchardHarvestKey(role: "client", thread: "clientTick");
        var addr = BaseAddress + 0x110;
        var sig = RegisterFunction("orchard/ClientHarvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] * 3u,
            new SigArg("amount", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig)).Adapter!;
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(key));

        // Simulate real Services.RequireTickThread throwing InvalidOperationException when Game.IsTickThread is false
        // (e.g., nested direct call to a SigInvoke.Tick adapter during a between-Pre/Post client game callback).
        TypedHooks.RequireTick = Services.RequireTickThread;
        using (FakeLibraryBroker.WithBackend(isTickThread: false, onServerWorldThread: false))
        {
            var offTick = _broker.RunAsTick(consumer, LibraryRole.Client, world => binding.TryCall(world, 7u));
            Assert.Equal(LibraryStatus.Rejected, offTick.Status);
            Assert.Equal(0, FakeTyped.OriginalCalls);
            Assert.Empty(_broker.Faults);
        }

        // Once back on the tick thread, the member must NOT be permanently faulted.
        using (FakeLibraryBroker.WithBackend(isTickThread: true, onServerWorldThread: false))
        {
            var recovered = _broker.RunAsTick(consumer, LibraryRole.Client, world => binding.TryCall(world, 7u));
            Assert.True(recovered.Succeeded, recovered.Reason);
            Assert.Equal(21u, recovered.Value);
            Assert.Equal(1, FakeTyped.OriginalCalls);
        }
    }

    [Fact]
    public void PendingAndRefusedHookStateIsReflectedInAdapterStatusReasonAndDispatch()
    {
        var provider = MakePeer("orchard");
        var consumer = MakePeer("overrider");
        var key = OrchardHarvestKey();
        var addr = BaseAddress + 0x120;
        var sig = RegisterFunction("orchard/Harvest", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = (uint)f->Gpr[0] + 1u,
            new SigArg("amount", SigKind.U32, 4));

        FakeTyped.InstallReady = 0;
        var pending = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, key, sig));
        Assert.True(pending.Ok);
        Assert.True(pending.Pending);
        using var adapter = pending.Adapter!;
        Assert.Equal(LibraryStatus.Pending, adapter.Status);

        // Even with an override that does not invoke original, late hook refusal makes the adapter unavailable.
        var overrideCalls = 0;
        using var ov = TestMods.As(consumer.Mod, () =>
            consumer.Mod.Libraries.Override(key, (_, _) =>
            {
                overrideCalls++;
                return LibraryAnswer<uint>.Accept(777u);
            }));

        FakeTyped.InstallReady = 1;
        FakeTyped.Refuse = HooksNative.SigMismatch;
        FakeTyped.RefusalText = "changed on build";
        TestMods.DrainPending(provider.Mod);

        Assert.Equal(HookRegistrationState.Refused, adapter.HookState);
        Assert.Equal(LibraryStatus.Unavailable, adapter.Status);
        Assert.Contains("changed on build", adapter.Reason);

        var ownerDispatch = _broker.RunAsTick(provider, LibraryRole.Authority, world => adapter.Dispatch(world, 9u));
        Assert.Equal(LibraryStatus.Unavailable, ownerDispatch.Status);
        Assert.Equal(0, overrideCalls);
    }

    [Fact]
    public void ConstrainedIntegerEnumAndPortableShapesEnforceBoundsAndNullsWithoutFaultingProvider()
    {
        var provider = MakePeer("shaped");
        var consumer = MakePeer("caller");

        // 1) SigDescriptor Attach with min/max input and enum output.
        var boundedContract = ContractJson(
            "shaped:api.grade",
            input: "{\"max\":\"100\",\"min\":\"1\",\"type\":\"u32\"}",
            output: "{\"type\":\"enum\",\"values\":{\"High\":\"2\",\"Low\":\"1\"}}");
        var boundedKey = new LibraryGameFunction<uint, int>("shaped:api.grade", boundedContract);
        var addr = BaseAddress + 0x130;
        var nativeReply = 1;
        var sig = RegisterFunction(
            "shaped/Grade",
            addr,
            SigKind.S32,
            SigInvoke.Tick,
            f => f->Rax = unchecked((ulong)(long)nativeReply),
            new SigArg("score", SigKind.U32, 4));

        using var adapter = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, boundedKey, sig)).Adapter!;
        var binding = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(boundedKey));

        // Out-of-bounds engine input (0 < min 1) skips dispatch cleanly without polluting broker dispatch count.
        var dispatchesBefore = _broker.DispatchCount;
        var outOfBoundsEngine = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = 1, f => f->Gpr[0] = 0u);
        Assert.Equal(1UL, outOfBoundsEngine.Rax);
        Assert.Equal(dispatchesBefore, _broker.DispatchCount);

        // Native returning an unmapped enum value (99) declines cleanly on direct call without returning Accept(99).
        nativeReply = 99;
        var badDirect = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 50u));
        Assert.Equal(LibraryStatus.Rejected, badDirect.Status);
        Assert.Empty(_broker.Faults);

        // Native returning unmapped enum value (99) on engine call preserves raw 99 once and does not run Observe.
        var observed = new List<int>();
        using var obs = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Observe(boundedKey, (_, rep) => observed.Add(rep)));
        var badEngine = FakeTyped.CallTyped(LinkAt(addr), f => f->Rax = 99, f => f->Gpr[0] = 50u);
        Assert.Equal(99UL, badEngine.Rax);
        Assert.Empty(observed);

        // Valid return recovers cleanly.
        nativeReply = 2;
        var okDirect = _broker.RunAsTick(consumer, LibraryRole.Authority, world => binding.TryCall(world, 50u));
        Assert.True(okDirect.Succeeded);
        Assert.Equal(2, okDirect.Value);
        Assert.Equal([2], observed);

        // 2) LibraryGameBridge enforces non-null strings, maxBytes UTF-8, surrogates, and min/max on both paths.
        var textContract = ContractJson(
            "shaped:api.tag",
            input: "{\"fields\":[{\"maxBytes\":4,\"name\":\"label\",\"type\":\"text\"},{\"max\":\"10\",\"min\":\"1\",\"name\":\"count\",\"type\":\"u32\"}]}",
            output: "{\"maxBytes\":4,\"type\":\"text\"}");
        var textKey = new LibraryGameFunction<(string, uint), string>("shaped:api.tag", textContract);

        LibraryGameBridge<(string, uint), string>? bridge = null;
        string? nextBridgeReply = "ok";
        var passthroughReply = "";
        bridge = TestMods.As(provider.Mod, () => LibraryGameAdapter.Create(
            provider.Mod.Libraries,
            textKey,
            directOriginal: req =>
            {
                var outcome = bridge!.DispatchFromGame(req, _ => LibraryAnswer<string>.Accept(nextBridgeReply!));
                if (outcome.Granted)
                {
                    passthroughReply = outcome.Value;
                    return LibraryAnswer<string>.Accept(outcome.Value);
                }
                return LibraryAnswer<string>.Reject();
            }));
        using var ownedBridge = bridge;

        var beforeCallbacks = provider.RunCallbackCalls;
        // Null non-nullable text, over-budget UTF-8 ("ééé" = 6 bytes > 4), lone surrogate, and out-of-range u32 fail upfront.
        Assert.Equal(LibraryStatus.InvalidRequest, TestMods.As(provider.Mod, () => bridge.DispatchFromGame((null!, 1u), _ => LibraryAnswer<string>.Accept("ok"))).Status);
        Assert.Equal(LibraryStatus.InvalidRequest, TestMods.As(provider.Mod, () => bridge.DispatchFromGame(("ééé", 1u), _ => LibraryAnswer<string>.Accept("ok"))).Status);
        Assert.Equal(LibraryStatus.InvalidRequest, TestMods.As(provider.Mod, () => bridge.DispatchFromGame(("\uD800", 1u), _ => LibraryAnswer<string>.Accept("ok"))).Status);
        Assert.Equal(LibraryStatus.InvalidRequest, TestMods.As(provider.Mod, () => bridge.DispatchFromGame(("ok", 0u), _ => LibraryAnswer<string>.Accept("ok"))).Status);
        Assert.Equal(beforeCallbacks, provider.RunCallbackCalls);

        // Direct passthrough rejects invalid reply (null / >4 bytes) cleanly without returning Granted.
        var textBind = TestMods.As(consumer.Mod, () => consumer.Mod.Libraries.Bind(textKey));
        nextBridgeReply = null;
        var nullReply = _broker.RunAsTick(consumer, LibraryRole.Authority, world => textBind.TryCall(world, ("hi", 2u)));
        Assert.Equal(LibraryStatus.Rejected, nullReply.Status);
        nextBridgeReply = "12345";
        var longReply = _broker.RunAsTick(consumer, LibraryRole.Authority, world => textBind.TryCall(world, ("hi", 2u)));
        Assert.Equal(LibraryStatus.Rejected, longReply.Status);
        nextBridgeReply = "good";
        var goodReply = _broker.RunAsTick(consumer, LibraryRole.Authority, world => textBind.TryCall(world, ("hi", 2u)));
        Assert.True(goodReply.Succeeded);
        Assert.Equal("good", goodReply.Value);
        Assert.Equal("good", passthroughReply);

        // 3) Malformed contract shapes fail closed at Attach/Create.
        var badMinMax = new LibraryGameFunction<uint, uint>("shaped:api.badbounds",
            ContractJson("shaped:api.badbounds", input: "{\"max\":\"5\",\"min\":\"10\",\"type\":\"u32\"}"));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, badMinMax, _ => LibraryAnswer<uint>.Accept(1u))));

        var badNullable = new LibraryGameFunction<uint, uint>("shaped:api.badnull",
            ContractJson("shaped:api.badnull", input: "{\"nullable\":false,\"type\":\"u32\"}"));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, badNullable, _ => LibraryAnswer<uint>.Accept(1u))));

        var badText = new LibraryGameFunction<string, uint>("shaped:api.badtext",
            ContractJson("shaped:api.badtext", input: "{\"type\":\"text\"}"));
        Assert.Throws<ArgumentException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, badText, _ => LibraryAnswer<uint>.Accept(1u))));
    }

    [Fact]
    public void BridgeMarksOriginalInvokedOnThrowAndGuardsPassthroughSliceGuardAndDelegateWrappers()
    {
        var provider = MakePeer("orchard");
        var foreign = MakePeer("foreign");
        var key = OrchardHarvestKey();

        // Delegate-wrapper smuggling (foreignDelegate.Invoke) must fail closed on Create and DispatchFromGame.
        Func<uint, LibraryAnswer<uint>> raw = x => LibraryAnswer<uint>.Accept(x);
        Func<uint, LibraryAnswer<uint>> wrapped = raw.Invoke;
        Assert.Throws<InvalidOperationException>(() => TestMods.As(provider.Mod, () =>
            LibraryGameAdapter.Create(provider.Mod.Libraries, key, directOriginal: wrapped)));

        LibraryGameBridge<uint, uint>? bridge = null;
        var passthroughCalls = 0;
        bridge = TestMods.As(provider.Mod, () => LibraryGameAdapter.Create(
            provider.Mod.Libraries,
            key,
            directOriginal: req =>
            {
                // Foreign mod attempting to call DispatchFromGame during active direct passthrough must NOT consume it.
                var hijack = TestMods.As(foreign.Mod, () =>
                    bridge!.DispatchFromGame(req, x => LibraryAnswer<uint>.Accept(x + 999u)));
                Assert.Equal(LibraryStatus.UnauthorizedOrigin, hijack.Status);
                Assert.False(hijack.Passthrough);

                // Provider's own call still consumes the passthrough once.
                var mine = bridge!.DispatchFromGame(req, x =>
                {
                    passthroughCalls++;
                    return LibraryAnswer<uint>.Accept(x * 2u);
                });
                Assert.True(mine.Passthrough);
                Assert.True(mine.Granted);
                return LibraryAnswer<uint>.Accept(mine.Value);
            }));
        using var ownedBridge = bridge;

        // 1) Direct call survives attempted passthrough hijack and invokes original once.
        var consumerBind = TestMods.As(foreign.Mod, () => foreign.Mod.Libraries.Bind(key));
        var direct = _broker.RunAsTick(foreign, LibraryRole.Authority, world => consumerBind.TryCall(world, 6u));
        Assert.True(direct.Succeeded);
        Assert.Equal(12u, direct.Value);
        Assert.Equal(1, passthroughCalls);

        // 2) Wrapped delegate rejected on DispatchFromGame.
        var wrappedOutcome = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(5u, wrapped));
        Assert.True(wrappedOutcome.Ignored);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, wrappedOutcome.Status);

        // 3) SliceGuard.Depth > 0 rejected upfront on DispatchFromGame without calling RunGameCallback.
        var callsBeforeSlice = provider.RunCallbackCalls;
        SliceGuard.Depth++;
        try
        {
            var inSlice = TestMods.As(provider.Mod, () =>
                bridge.DispatchFromGame(5u, x => LibraryAnswer<uint>.Accept(x)));
            Assert.True(inSlice.Ignored);
            Assert.Equal(LibraryStatus.WrongThread, inSlice.Status);
            Assert.Equal(callsBeforeSlice, provider.RunCallbackCalls);
        }
        finally { SliceGuard.Depth--; }

        // 4) If invokeOriginal runs and throws, OriginalInvoked MUST be true so callers never replay it.
        var enteredOriginal = 0;
        var faulted = TestMods.As(provider.Mod, () => bridge.DispatchFromGame(5u, _ =>
        {
            enteredOriginal++;
            throw new InvalidOperationException("mid-operation failure");
        }));
        Assert.True(faulted.Ignored);
        Assert.Equal(LibraryStatus.ProviderFault, faulted.Status);
        Assert.Equal(1, enteredOriginal);
        Assert.True(faulted.OriginalInvoked);
    }

    [Fact]
    public void DisposedAdapterAndBridgeUnsubscribeFromModContextAndReleaseReferences()
    {
        var provider = MakePeer("orchard");
        var keyA = OrchardHarvestKey(owner: "orchard");
        var keyB = new LibraryGameFunction<uint, uint>("orchard:api.second", ContractJson("orchard:api.second"));
        var addr = BaseAddress + 0x140;
        var sig = RegisterFunction("orchard/ReleaseCheck", addr, SigKind.U32, SigInvoke.Tick, f => f->Rax = f->Gpr[0],
            new SigArg("amount", SigKind.U32, 4));

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        (WeakReference AdapterWeak, WeakReference BridgeWeak) CreateAndDispose()
        {
            var attached = TestMods.As(provider.Mod, () => LibraryGameAdapter.Attach(provider.Mod.Libraries, keyA, sig));
            Assert.True(attached.Ok);
            var bridge = TestMods.As(provider.Mod, () => LibraryGameAdapter.Create(
                provider.Mod.Libraries, keyB, directOriginal: x => LibraryAnswer<uint>.Accept(x)));

            var wAdapter = new WeakReference(attached.Adapter!);
            var wBridge = new WeakReference(bridge);
            attached.Adapter!.Dispose();
            bridge.Dispose();
            return (wAdapter, wBridge);
        }

        // Simulate host Member.Release() releasing its delegate reference so only ModContext subscriptions
        // could keep disposed handles alive.
        var (adapterWeak, bridgeWeak) = CreateAndDispose();
        _broker.ClearDeclarationsForGcTest(provider);

        for (var i = 0; i < 4 && (adapterWeak.IsAlive || bridgeWeak.IsAlive); i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(adapterWeak.IsAlive, "Disposed LibraryGameAdapter remained rooted on ModContext.");
        Assert.False(bridgeWeak.IsAlive, "Disposed LibraryGameBridge remained rooted on ModContext.");
    }

    private sealed class ZeroAllocLibraryClient(ModContext mod) : ILibraryClient, ILibraryGameCallbackClient, ILibraryInvocation<uint, uint>
    {
        private readonly object _stamp = new();
        private Func<uint, LibraryAnswer<uint>>? _original;

        public LibraryStatus Status => LibraryStatus.Success;
        public bool MayReceiveEvent => true;
        public bool TryEnterEvent() => true;
        public void LeaveEvent() { }
        public LibraryWorld Capture() => new(LibraryStatus.Success, _stamp, 1, LibraryRole.Authority);
        public string? Origin => mod.Info.Id;
        public string? Caller => null;
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Unavailable;
        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) =>
            throw new NotSupportedException();
        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key) => new((ILibraryInvocation<T, R>)(object)this);
        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order) => new(LibraryStatus.Unavailable);

        public LibraryToken<T, R> DeclareGameAdapter<T, R>(LibraryDescriptor key, Delegate implementation)
        {
            _original = (Func<uint, LibraryAnswer<uint>>)implementation;
            return new((ILibraryInvocation<T, R>)(object)this);
        }

        public LibraryStatus RunGameCallback<TCallback>(LibraryRole role, ref TCallback callback)
            where TCallback : struct, ILibraryOwnedCallback
        {
            callback.Invoke(new LibraryWorld(LibraryStatus.Success, _stamp, 1, role));
            return LibraryStatus.Success;
        }

        public LibraryResult<uint> Run(LibraryWorld world, uint input, uint initial, ILibraryProduct? product = null)
        {
            var ans = _original!(input);
            return ans.TryGetValue(out var v) ? new(LibraryStatus.Success, v) : new(LibraryStatus.Rejected);
        }
    }

    [Fact]
    public void SteadyStateAdapterAndBridgeHotPathsAllocateZeroBytes()
    {
        var mod = FakeLibraryBroker.CreateMod("fastmod", ModSide.Server, advanced: true, owner: (ulong)(900 + Interlocked.Increment(ref _seq)));
        _mods.Add(mod);
        var client = new ZeroAllocLibraryClient(mod);
        mod.Libraries = new ModLibraries(client);

        var keyA = OrchardHarvestKey(owner: "fastmod");
        var addr = BaseAddress + 0x150;
        var sig = new SigDescriptor("fastmod/FastA", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("amount", SigKind.U32, 4));
        FakeTyped.SymbolTable["fastmod/FastA"] = addr;
        FakeTyped.Function nativeBody = static f => f->Rax = (uint)f->Gpr[0] + 1u;
        FakeTyped.Functions[addr] = frame => frame->Rax = (uint)frame->Gpr[0] + 1u;

        using var adapter = TestMods.As(mod, () => LibraryGameAdapter.Attach(mod.Libraries, keyA, sig)).Adapter!;
        var link = LinkAt(addr);
        var world = client.Capture();
        // Measure raw TypedHooks.Detour and TypedHooks.Invoke baseline allocations (same symbol length) so we assert
        // strictly 0 extra bytes allocated by LibraryGameAdapter itself on both engine-originated and direct call paths.
        var rawAddr = BaseAddress + 0x154;
        var rawSig = new SigDescriptor("fastmod/FastB", SigKind.U32, 4, false, SigInvoke.Tick, new SigArg("amount", SigKind.U32, 4));
        FakeTyped.SymbolTable["fastmod/FastB"] = rawAddr;
        FakeTyped.Functions[rawAddr] = frame => frame->Rax = (uint)frame->Gpr[0] + 1u;
        using var rawHook = TestMods.As(mod, () => TypedHooks.Detour(rawSig, static call => call.CallOriginal())).Handle!;
        var rawLink = LinkAt(rawAddr);
        var stack = new ulong[16];
        FakeTyped.Function setArg = static f => f->Gpr[0] = 41u;

        // Warm up thread-static stacks, caches, and JIT.
        Assert.Equal(42UL, FakeTyped.CallTyped(rawLink, nativeBody, setArg, stack).Rax);
        var warmEngine = FakeTyped.CallTyped(link, nativeBody, setArg, stack);
        Assert.Equal(42UL, warmEngine.Rax);
        TestMods.As(mod, () =>
        {
            var rawFrame = default(SigFrame);
            rawFrame.SetInt(0, 41u);
            TypedHooks.Invoke(rawSig, ref rawFrame);
            Assert.Equal(42UL, rawFrame.RetInt);
            Assert.Equal(42u, adapter.Dispatch(world, 41u).Value);
        });

        var r0 = GC.GetAllocatedBytesForCurrentThread();
        var rawEngine = FakeTyped.CallTyped(rawLink, nativeBody, setArg, stack);
        var r1 = GC.GetAllocatedBytesForCurrentThread();
        var hotEngine = FakeTyped.CallTyped(link, nativeBody, setArg, stack);
        var r2 = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(42UL, rawEngine.Rax);
        Assert.Equal(42UL, hotEngine.Rax);
        Assert.Equal(0L, (r2 - r1) - (r1 - r0));

        TestMods.As(mod, () =>
        {
            var rawFrame = default(SigFrame);
            rawFrame.SetInt(0, 41u);
            var d0 = GC.GetAllocatedBytesForCurrentThread();
            TypedHooks.Invoke(rawSig, ref rawFrame);
            var d1 = GC.GetAllocatedBytesForCurrentThread();
            var hotDirect = adapter.Dispatch(world, 41u);
            var d2 = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(42UL, rawFrame.RetInt);
            Assert.Equal(42u, hotDirect.Value);
            Assert.Equal(0L, (d2 - d1) - (d1 - d0));
        });

        // Bridge steady-state DispatchFromGame and direct Dispatch must allocate 0 bytes.
        var mod2 = FakeLibraryBroker.CreateMod("fastbridge", ModSide.Server, advanced: true, owner: (ulong)(900 + Interlocked.Increment(ref _seq)));
        _mods.Add(mod2);
        var client2 = new ZeroAllocLibraryClient(mod2);
        mod2.Libraries = new ModLibraries(client2);
        var keyB = OrchardHarvestKey(owner: "fastbridge");
        Func<uint, LibraryAnswer<uint>> staticOrig = static x => LibraryAnswer<uint>.Accept(x + 1u);
        using var bridge = TestMods.As(mod2, () => LibraryGameAdapter.Create(mod2.Libraries, keyB, directOriginal: staticOrig));
        var world2 = client2.Capture();

        TestMods.As(mod2, () =>
        {
            var warm1 = bridge.DispatchFromGame(41u, staticOrig);
            Assert.Equal(42u, warm1.Value);
            var warm2 = bridge.Dispatch(world2, 41u);
            Assert.Equal(42u, warm2.Value);

            var b0 = GC.GetAllocatedBytesForCurrentThread();
            var r1 = bridge.DispatchFromGame(41u, staticOrig);
            var b1 = GC.GetAllocatedBytesForCurrentThread();
            var r2 = bridge.Dispatch(world2, 41u);
            var b2 = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(42u, r1.Value);
            Assert.Equal(42u, r2.Value);
            Assert.Equal(0L, b1 - b0);
            Assert.Equal(0L, b2 - b1);
        });
    }
}
