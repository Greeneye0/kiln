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
}
