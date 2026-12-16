// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class LibraryGameFunctionTests : KilnTest
{
    private const string HarvestContract =
        """{"effect":"mutation","input":"u32","kind":"gameFunction","modes":["after","before","call","cancel","edit","observe","override"],"name":"api.harvest","output":"u32","role":"authority","scope":"world","thread":"serverTick","units":"fruit","version":"1.0.0"}""";

    private static readonly LibraryGameFunction<uint, uint> Harvest = new("orchard:api.harvest", HarvestContract);

    [Fact]
    public void Key_preserves_id_contract_and_value_equality()
    {
        var a = new LibraryGameFunction<uint, uint>("orchard:api.harvest", HarvestContract);
        var b = new LibraryGameFunction<uint, uint>("orchard:api.harvest", HarvestContract);
        var c = new LibraryGameFunction<uint, uint>("orchard:api.other", HarvestContract);

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.NotEqual(a, c);
        Assert.True(a != c);
        var (id, contract) = a;
        Assert.Equal("orchard:api.harvest", id);
        Assert.Equal(HarvestContract, contract);
    }

    [Fact]
    public void Libraries_are_supported_without_experimental_diagnostics()
    {
        Type[] types =
        [
            typeof(ModLibraries),
            typeof(EmfLua),
            typeof(LibraryCall<,>),
            typeof(LibraryGameFunction<,>),
            typeof(LibraryGameSource<,>),
            typeof(LibraryGameChange<,>),
            typeof(LibraryOriginal<,>),
            typeof(LibraryAnswerExtensions),
        ];

        foreach (var type in types)
        {
            var attr = type.GetCustomAttribute<ExperimentalAttribute>();
            Assert.Null(attr);
        }
    }

    [Fact]
    public void GameChange_factories_and_default_report_expected_verdicts()
    {
        LibraryGameChange<uint, string> uninitialized = default;
        Assert.Equal(LibraryGameVerdict.Pass, uninitialized.Verdict);
        Assert.Equal(0u, uninitialized.Request);
        Assert.Null(uninitialized.Reply);

        var pass = LibraryGameChange<uint, string>.Pass();
        Assert.Equal(LibraryGameVerdict.Pass, pass.Verdict);
        Assert.Equal(0u, pass.Request);
        Assert.Null(pass.Reply);

        var edit = LibraryGameChange<uint, string>.Edit(7u);
        Assert.Equal(LibraryGameVerdict.Edit, edit.Verdict);
        Assert.Equal(7u, edit.Request);
        Assert.Null(edit.Reply);

        var cancel = LibraryGameChange<uint, string>.Cancel("stopped");
        Assert.Equal(LibraryGameVerdict.Cancel, cancel.Verdict);
        Assert.Equal(0u, cancel.Request);
        Assert.Equal("stopped", cancel.Reply);
    }

    [Fact]
    public void AnswerExtensions_inspect_accepted_rejected_and_default_answers()
    {
        var accepted = LibraryAnswer<uint>.Accept(42u);
        Assert.True(accepted.IsAccepted());
        Assert.False(accepted.IsRejected());
        Assert.True(accepted.TryGetValue(out var value));
        Assert.Equal(42u, value);

        var acceptedNull = LibraryAnswer<string?>.Accept(null);
        Assert.True(acceptedNull.IsAccepted());
        Assert.False(acceptedNull.IsRejected());
        Assert.True(acceptedNull.TryGetValue(out var nullable));
        Assert.Null(nullable);

        var rejected = LibraryAnswer<uint>.Reject();
        Assert.False(rejected.IsAccepted());
        Assert.True(rejected.IsRejected());
        Assert.False(rejected.TryGetValue(out var rejectedVal));
        Assert.Equal(0u, rejectedVal);

        LibraryAnswer<uint> empty = default;
        Assert.False(empty.IsAccepted());
        Assert.False(empty.IsRejected());
        Assert.False(empty.TryGetValue(out var emptyVal));
        Assert.Equal(0u, emptyVal);
    }

    [Fact]
    public void LibraryOriginal_enforces_default_null_weak_lifetime_and_shared_copy_state()
    {
        LibraryOriginal<uint, uint> empty = default;
        var emptyReply = empty.Invoke(3u);
        Assert.False(emptyReply.IsAccepted());
        Assert.False(emptyReply.IsRejected());
        Assert.Equal(LibraryStatus.Unavailable, emptyReply.Status);

        Assert.Throws<ArgumentNullException>(() => new LibraryOriginal<uint, uint>(null!));

        var calls = 0;
        var gate = new SingleUseOriginal<uint, uint>(req =>
        {
            calls++;
            return LibraryAnswer<uint>.Accept(req * 2u);
        });
        var original = new LibraryOriginal<uint, uint>(gate);
        var copy = original;

        // Cross-thread call must fail without consuming the single invocation.
        LibraryAnswer<uint> offThread = LibraryAnswer<uint>.Accept(999u);
        var worker = new Thread(() => offThread = original.Invoke(5u));
        worker.Start();
        worker.Join();
        Assert.Equal(LibraryStatus.Unavailable, offThread.Status);
        Assert.Equal(0, calls);

        // First call on the owning thread succeeds.
        var first = original.Invoke(5u);
        Assert.True(first.TryGetValue(out var result));
        Assert.Equal(10u, result);
        Assert.Equal(1, calls);

        // Second call via copied struct must not re-invoke original.
        var second = copy.Invoke(5u);
        Assert.Equal(LibraryStatus.Unavailable, second.Status);
        Assert.Equal(1, calls);

        // Closed gate rejects even if never invoked.
        var neverCalled = 0;
        var closedGate = new SingleUseOriginal<uint, uint>(_ =>
        {
            neverCalled++;
            return LibraryAnswer<uint>.Accept(1u);
        });
        var closedToken = new LibraryOriginal<uint, uint>(closedGate);
        closedGate.Close();
        Assert.Equal(LibraryStatus.Unavailable, closedToken.Invoke(1u).Status);
        Assert.Equal(0, neverCalled);
        GC.KeepAlive(gate);
        GC.KeepAlive(closedGate);
    }

    [Fact]
    public void LibraryOriginal_does_not_retain_host_callback_after_collection()
    {
        var (token, weakRef) = CreateEscapedOriginal();

        for (var i = 0; i < 6 && weakRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weakRef.IsAlive);
        Assert.Equal(LibraryStatus.Unavailable, token.Invoke(9u).Status);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (LibraryOriginal<uint, uint> Token, WeakReference Weak) CreateEscapedOriginal()
        {
            var inner = new SingleUseOriginal<uint, uint>(x => LibraryAnswer<uint>.Accept(x));
            return (new LibraryOriginal<uint, uint>(inner), new WeakReference(inner));
        }
    }

    [Fact]
    public void GameSource_default_and_live_token_forward_status_reason_and_dispatch()
    {
        LibraryGameSource<uint, uint> empty = default;
        Assert.Equal(LibraryStatus.Unavailable, empty.Status);
        Assert.False(string.IsNullOrWhiteSpace(empty.Reason));
        var emptyResult = empty.Dispatch(default, 4u);
        Assert.Equal(LibraryStatus.Unavailable, emptyResult.Status);
        Assert.False(emptyResult.Succeeded);
        Assert.Equal(LibraryOutcome.NeverEntered, emptyResult.Outcome);

        var expectedWorld = new LibraryWorld(LibraryStatus.Success, new object(), 7, LibraryRole.Authority);
        LibraryWorld seenWorld = default;
        uint seenInput = 0;
        uint seenInitial = 99;
        ILibraryProduct? seenProduct = null;
        var invocation = new StubInvocation<uint, uint>(LibraryStatus.Success, (w, input, init, prod) =>
        {
            seenWorld = w;
            seenInput = input;
            seenInitial = init;
            seenProduct = prod;
            return new LibraryResult<uint>(LibraryStatus.Success, input + 3u);
        });
        var source = new LibraryGameSource<uint, uint>(new LibraryToken<uint, uint>(invocation));

        Assert.Equal(LibraryStatus.Success, source.Status);
        Assert.Equal("Completed.", source.Reason);
        var result = source.Dispatch(expectedWorld, 11u);
        Assert.True(result.Succeeded);
        Assert.Equal(14u, result.Value);
        Assert.Equal(expectedWorld, seenWorld);
        Assert.Equal(11u, seenInput);
        Assert.Equal(0u, seenInitial);
        Assert.Null(seenProduct);

        invocation.CurrentStatus = LibraryStatus.Pending;
        Assert.Equal(LibraryStatus.Pending, source.Status);
        GC.KeepAlive(invocation);
    }

    [Fact]
    public void GameSource_does_not_retain_retired_invocation_after_collection()
    {
        var (source, weakRef) = CreateEscapedSource();

        for (var i = 0; i < 6 && weakRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weakRef.IsAlive);
        Assert.Equal(LibraryStatus.StaleGeneration, source.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, source.Dispatch(default, 1u).Status);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (LibraryGameSource<uint, uint> Source, WeakReference Weak) CreateEscapedSource()
        {
            var inv = new StubInvocation<uint, uint>(LibraryStatus.Success, (_, x, _, _) => new(LibraryStatus.Success, x));
            return (new LibraryGameSource<uint, uint>(new LibraryToken<uint, uint>(inv)), new WeakReference(inv));
        }
    }

    [Fact]
    public void ModLibraries_Define_and_Bind_route_through_existing_ILibraryClient_with_gameFunction_kind()
    {
        var client = new RecordingLibraryClient();
        var libraries = new ModLibraries(client);
        Func<uint, LibraryAnswer<uint>> original = static amount => LibraryAnswer<uint>.Accept(amount + 1u);

        var source = libraries.Define(Harvest, original);
        Assert.Single(client.Declares);
        var declared = client.Declares[0];
        Assert.Equal("orchard:api.harvest", declared.Key.Id);
        Assert.Equal(HarvestContract, declared.Key.Contract);
        Assert.Equal("gameFunction", declared.Key.Kind);
        Assert.Same(original, declared.Implementation);
        Assert.Null(declared.Source);
        Assert.Equal(LibraryStatus.Success, source.Status);
        Assert.Equal(6u, source.Dispatch(client.Capture(), 5u).Value);

        var binding = libraries.Bind(Harvest);
        Assert.Single(client.Binds);
        var bound = client.Binds[0];
        Assert.Equal("orchard:api.harvest", bound.Id);
        Assert.Equal(HarvestContract, bound.Contract);
        Assert.Equal("gameFunction", bound.Kind);
        Assert.Equal(LibraryStatus.Success, binding.Status);
        Assert.Equal(10u, binding.TryCall(client.Capture(), 9u).Value);

        // Null original throws even without an active client.
        Assert.Throws<ArgumentNullException>("original", () => libraries.Define(Harvest, null!));
        Assert.Throws<ArgumentNullException>("original", () => ModLibraries.None.Define(Harvest, null!));
        Assert.Throws<InvalidOperationException>(() => ModLibraries.None.Define(Harvest, original));

        var noneBinding = ModLibraries.None.Bind(Harvest);
        Assert.Equal(LibraryStatus.Unavailable, noneBinding.Status);
        Assert.Equal(LibraryStatus.Unavailable, noneBinding.TryCall(default, 1u).Status);
    }

    [Fact]
    public void ModLibraries_hook_subscriptions_use_distinct_phase_delegates_and_preserve_owner_assembly()
    {
        var client = new RecordingLibraryClient();
        var libraries = new ModLibraries(client);
        var thisAssembly = typeof(LibraryGameFunctionTests).Assembly;

        Func<uint, LibraryGameChange<uint, uint>> before = static req => LibraryGameChange<uint, uint>.Edit(req + 1u);
        Func<uint, LibraryOriginal<uint, uint>, LibraryAnswer<uint>> over = static (req, orig) => orig.Invoke(req);
        uint afterSeenReq = 0, afterSeenRep = 0;
        Action<uint, uint> after = (req, rep) => { afterSeenReq = req; afterSeenRep = rep; };
        uint obsSeenReq = 0, obsSeenRep = 0;
        Action<uint, uint> observe = (req, rep) => { obsSeenReq = req; obsSeenRep = rep; };

        using var sBefore = libraries.Before(Harvest, before, priority: 25);
        using var sAfter = libraries.After(Harvest, after, priority: -5);
        using var sObserve = libraries.Observe(Harvest, observe, priority: 10);
        using var sOverride = libraries.Override(Harvest, over, priority: 3);

        Assert.Equal(4, client.Subscribes.Count);

        var rBefore = client.Subscribes[0];
        Assert.Equal(new LibraryDescriptor("orchard:api.harvest", HarvestContract, "gameFunction"), rBefore.Key);
        Assert.Same(before, rBefore.Handler);
        Assert.Equal(25, rBefore.Order.Priority);

        var rAfter = client.Subscribes[1];
        Assert.Equal(new LibraryDescriptor("orchard:api.harvest", HarvestContract, "gameFunction"), rAfter.Key);
        var afterDel = Assert.IsType<LibraryGameAfter<uint, uint>>(rAfter.Handler);
        Assert.Equal(-5, rAfter.Order.Priority);
        Assert.Same(after.Method, afterDel.Method);
        Assert.Same(after.Target, afterDel.Target);
        Assert.Same(thisAssembly, afterDel.Method.Module.Assembly);
        Assert.Same(thisAssembly, afterDel.Target!.GetType().Assembly);
        afterDel(3u, 9u);
        Assert.Equal((3u, 9u), (afterSeenReq, afterSeenRep));

        var rObserve = client.Subscribes[2];
        Assert.Equal(new LibraryDescriptor("orchard:api.harvest", HarvestContract, "gameFunction"), rObserve.Key);
        var observeDel = Assert.IsType<LibraryGameObserve<uint, uint>>(rObserve.Handler);
        Assert.Equal(10, rObserve.Order.Priority);
        Assert.Same(observe.Method, observeDel.Method);
        Assert.Same(observe.Target, observeDel.Target);
        Assert.Same(thisAssembly, observeDel.Method.Module.Assembly);
        Assert.Same(thisAssembly, observeDel.Target!.GetType().Assembly);
        observeDel(4u, 12u);
        Assert.Equal((4u, 12u), (obsSeenReq, obsSeenRep));

        var rOverride = client.Subscribes[3];
        Assert.Equal(new LibraryDescriptor("orchard:api.harvest", HarvestContract, "gameFunction"), rOverride.Key);
        Assert.Same(over, rOverride.Handler);
        Assert.Equal(3, rOverride.Order.Priority);

        // Null handlers throw ArgumentNullException both with a client and with ModLibraries.None.
        Assert.Throws<ArgumentNullException>("handler", () => libraries.Before(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => libraries.After(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => libraries.Observe(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => libraries.Override(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => ModLibraries.None.Before(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => ModLibraries.None.After(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => ModLibraries.None.Observe(Harvest, null!));
        Assert.Throws<ArgumentNullException>("handler", () => ModLibraries.None.Override(Harvest, null!));

        // ModLibraries.None returns Unavailable subscriptions for valid handlers.
        Assert.Equal(LibraryStatus.Unavailable, ModLibraries.None.Before(Harvest, before).Status);
        Assert.Equal(LibraryStatus.Unavailable, ModLibraries.None.After(Harvest, after).Status);
        Assert.Equal(LibraryStatus.Unavailable, ModLibraries.None.Observe(Harvest, observe).Status);
        Assert.Equal(LibraryStatus.Unavailable, ModLibraries.None.Override(Harvest, over).Status);
    }

    [Fact]
    public void After_and_Observe_rebind_all_valid_single_target_delegate_shapes_and_leave_multicast_rejected()
    {
        var client = new RecordingLibraryClient();
        var libraries = new ModLibraries(client);
        var thisAssembly = typeof(LibraryGameFunctionTests).Assembly;

        // 1. Static method (Target == null)
        _staticSeen = (0u, 0u);
        libraries.After(Harvest, StaticHandler);
        var staticDel = Assert.IsType<LibraryGameAfter<uint, uint>>(client.Subscribes[^1].Handler);
        Assert.Null(staticDel.Target);
        Assert.Same(thisAssembly, staticDel.Method.Module.Assembly);
        staticDel(2u, 8u);
        Assert.Equal((2u, 8u), _staticSeen);

        // 2. Class instance method
        var recorder = new InstanceRecorder();
        libraries.Observe(Harvest, recorder.Record);
        var instanceDel = Assert.IsType<LibraryGameObserve<uint, uint>>(client.Subscribes[^1].Handler);
        Assert.Same(recorder, instanceDel.Target);
        instanceDel(5u, 15u);
        Assert.Equal((5u, 15u), recorder.Last);

        // 3. Value-type (struct) instance method
        var structRecorder = new StructRecorder();
        Action<uint, uint> structAction = structRecorder.Record;
        libraries.After(Harvest, structAction);
        var structDel = Assert.IsType<LibraryGameAfter<uint, uint>>(client.Subscribes[^1].Handler);
        Assert.Same(structAction.Target, structDel.Target);
        Assert.Same(thisAssembly, structDel.Method.Module.Assembly);
        _structLast = (0u, 0u);
        structDel(6u, 18u);
        Assert.Equal((6u, 18u), _structLast);

        // 4. Open instance method (Target == null, !IsStatic)
        var openKey = new LibraryGameFunction<InstanceRecorder, uint>("orchard:api.open", "{}");
        var openMethod = typeof(InstanceRecorder).GetMethod(nameof(InstanceRecorder.RecordOpen))!;
        var openAction = (Action<InstanceRecorder, uint>)Delegate.CreateDelegate(typeof(Action<InstanceRecorder, uint>), openMethod);
        libraries.After(openKey, openAction);
        var openDel = Assert.IsType<LibraryGameAfter<InstanceRecorder, uint>>(client.Subscribes[^1].Handler);
        Assert.Null(openDel.Target);
        Assert.Same(openMethod, openDel.Method);
        var openTarget = new InstanceRecorder();
        openDel(openTarget, 77u);
        Assert.Equal(77u, openTarget.OpenValue);

        // 5. Closed static method over first argument (non-null and null state)
        var closedMethod = typeof(LibraryGameFunctionTests).GetMethod(nameof(ClosedStaticHandler), BindingFlags.NonPublic | BindingFlags.Static)!;
        var state = new InstanceRecorder();
        var closedWithState = (Action<uint, uint>)Delegate.CreateDelegate(typeof(Action<uint, uint>), state, closedMethod);
        libraries.Observe(Harvest, closedWithState);
        var closedStateDel = Assert.IsType<LibraryGameObserve<uint, uint>>(client.Subscribes[^1].Handler);
        Assert.Same(state, closedStateDel.Target);
        closedStateDel(8u, 24u);
        Assert.Equal((8u, 24u), state.Last);

        _closedNullSeen = (0u, 0u);
        var closedWithNull = (Action<uint, uint>)Delegate.CreateDelegate(typeof(Action<uint, uint>), null, closedMethod);
        libraries.After(Harvest, closedWithNull);
        var closedNullDel = Assert.IsType<LibraryGameAfter<uint, uint>>(client.Subscribes[^1].Handler);
        Assert.Null(closedNullDel.Target);
        closedNullDel(9u, 27u);
        Assert.Equal((9u, 27u), _closedNullSeen);

        // 6. Contravariant delegate (object, object -> string, string)
        var textKey = new LibraryGameFunction<string, string>("orchard:api.note", "{}");
        _contraSeen = (null, null);
        Action<string, string> contra = ContravariantHandler;
        libraries.Observe(textKey, contra);
        var contraDel = Assert.IsType<LibraryGameObserve<string, string>>(client.Subscribes[^1].Handler);
        contraDel("a", "b");
        Assert.Equal(("a", "b"), _contraSeen);

        // 7. Multicast delegate is NOT rebound (stays raw Action<uint, uint> with length 2 so host rejects it).
        Action<uint, uint> multi = StaticHandler;
        multi += recorder.Record;
        libraries.After(Harvest, multi);
        Assert.Same(multi, client.Subscribes[^1].Handler);
        Assert.Equal(2, client.Subscribes[^1].Handler.GetInvocationList().Length);
        libraries.Observe(Harvest, multi);
        Assert.Same(multi, client.Subscribes[^1].Handler);

        // 8. Async-void handler retains AsyncStateMachineAttribute on Method so host rejects it.
        libraries.After(Harvest, AsyncVoidHandler);
        var asyncDel = Assert.IsType<LibraryGameAfter<uint, uint>>(client.Subscribes[^1].Handler);
        Assert.True(asyncDel.Method.IsDefined(typeof(AsyncStateMachineAttribute), false));
    }

    [Fact]
    public void Synthetic_gameFunction_broker_exercises_dispatch_call_before_override_after_and_observe()
    {
        var broker = new SyntheticGameBroker();
        var providerLibs = new ModLibraries(broker.ClientFor("orchard"));
        var consumerLibs = new ModLibraries(broker.ClientFor("picker"));
        var hookOnlyKey = new LibraryGameFunction<uint, uint>("orchard:api.internalTick", "{}");

        // Hook-only function: owner can dispatch, consumer cannot bind for direct calls.
        var hookOnlySource = providerLibs.Define(hookOnlyKey, amount => LibraryAnswer<uint>.Accept(amount + 100u));
        var deniedBind = consumerLibs.Bind(hookOnlyKey);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, deniedBind.Status);
        Assert.Equal(LibraryStatus.UnauthorizedOrigin, deniedBind.TryCall(consumerLibs.World, 1u).Status);
        var ownerResult = hookOnlySource.Dispatch(providerLibs.World, 5u);
        Assert.True(ownerResult.Succeeded);
        Assert.Equal(105u, ownerResult.Value);

        // Full-mode function: direct call and owner dispatch share the exact same hook chain.
        broker.AllowCall(Harvest.Id);
        var trace = new List<string>();
        var source = providerLibs.Define(Harvest, amount =>
        {
            trace.Add($"original:{amount}");
            return LibraryAnswer<uint>.Accept(amount * 2u);
        });
        var binding = consumerLibs.Bind(Harvest);
        Assert.Equal(LibraryStatus.Success, binding.Status);

        using var bLow = consumerLibs.Before(Harvest, req =>
        {
            trace.Add($"before-low:{req}");
            return LibraryGameChange<uint, uint>.Edit(req + 1u);
        }, priority: 1);
        using var bHigh = consumerLibs.Before(Harvest, req =>
        {
            trace.Add($"before-high:{req}");
            return req == 0u ? LibraryGameChange<uint, uint>.Cancel(77u) : LibraryGameChange<uint, uint>.Pass();
        }, priority: 10);
        using var over = consumerLibs.Override(Harvest, (req, orig) =>
        {
            trace.Add($"override:{req}");
            var ans = orig.Invoke(req);
            // Second invoke is rejected without re-entering original.
            Assert.Equal(LibraryStatus.Unavailable, orig.Invoke(req).Status);
            return ans.TryGetValue(out var fruit)
                ? LibraryAnswer<uint>.Accept(fruit + 10u)
                : ans;
        });
        using var aLow = consumerLibs.After(Harvest, (req, rep) => trace.Add($"after-low:{req}->{rep}"), priority: 1);
        using var aHigh = consumerLibs.After(Harvest, (req, rep) => trace.Add($"after-high:{req}->{rep}"), priority: 10);
        using var obs = consumerLibs.Observe(Harvest, (req, rep) => trace.Add($"observe:{req}->{rep}"), priority: 5);

        // Normal consumer call: Before(10 -> 1) -> Override -> Original(once) -> After(reversed: 1 -> 10) -> Observe.
        var callResult = binding.TryCall(consumerLibs.World, 4u);
        Assert.True(callResult.Succeeded);
        Assert.Equal(20u, callResult.Value);
        Assert.Equal(
        [
            "before-high:4",
            "before-low:4",
            "override:5",
            "original:5",
            "after-low:5->20",
            "after-high:5->20",
            "observe:5->20",
        ], trace);

        // Owner dispatch enters the same chain and honours cancellation (skips Override, Original, After; still runs Observe).
        trace.Clear();
        var cancelResult = source.Dispatch(providerLibs.World, 0u);
        Assert.True(cancelResult.Succeeded);
        Assert.Equal(77u, cancelResult.Value);
        Assert.Equal(["before-high:0", "observe:0->77"], trace);
    }

    [Fact]
    public void Internal_game_callback_bridge_delegates_without_changing_ILibraryClient()
    {
        // Plain ILibraryClient without ILibraryGameCallbackClient degrades safely.
        var plainClient = new RecordingLibraryClient();
        var plainLibs = new ModLibraries(plainClient);
        var plainCb = new RecordingOwnedCallback();
        Assert.Equal(LibraryStatus.Unavailable, plainLibs.RunGameCallback(LibraryRole.Authority, ref plainCb));
        Assert.Equal(0, plainCb.Calls);
        Assert.Equal(LibraryStatus.Unavailable, ModLibraries.None.RunGameCallback(LibraryRole.Authority, ref plainCb));
        Assert.Throws<ArgumentNullException>("original", () => plainLibs.DefineGameAdapter(Harvest, null!));
        Assert.Throws<InvalidOperationException>(() => plainLibs.DefineGameAdapter(Harvest, static x => LibraryAnswer<uint>.Accept(x)));
        Assert.Throws<InvalidOperationException>(() => ModLibraries.None.DefineGameAdapter(Harvest, static x => LibraryAnswer<uint>.Accept(x)));

        // Client implementing optional ILibraryGameCallbackClient receives adapter declare and ref struct callback.
        var adapterClient = new AdapterCapableLibraryClient();
        var adapterLibs = new ModLibraries(adapterClient);
        Func<uint, LibraryAnswer<uint>> original = static x => LibraryAnswer<uint>.Accept(x + 5u);

        var source = adapterLibs.DefineGameAdapter(Harvest, original);
        Assert.Single(adapterClient.AdapterDeclares);
        Assert.Equal(new LibraryDescriptor("orchard:api.harvest", HarvestContract, "gameFunction"), adapterClient.AdapterDeclares[0].Key);
        Assert.Same(original, adapterClient.AdapterDeclares[0].Implementation);
        Assert.Equal(LibraryStatus.Success, source.Status);

        var cb = new RecordingOwnedCallback { Source = source, Request = 12u };
        var status = adapterLibs.RunGameCallback(LibraryRole.Authority, ref cb);
        Assert.Equal(LibraryStatus.Success, status);
        Assert.Equal(LibraryRole.Authority, adapterClient.LastRole);
        Assert.Equal(1, cb.Calls);
        Assert.Equal(LibraryRole.Authority, cb.SeenWorld.Role);
        Assert.True(cb.Result.Succeeded);
        Assert.Equal(17u, cb.Result.Value);
    }

    private struct RecordingOwnedCallback : ILibraryOwnedCallback
    {
        public LibraryGameSource<uint, uint> Source;
        public uint Request;
        public int Calls;
        public LibraryWorld SeenWorld;
        public LibraryResult<uint> Result;

        public void Invoke(LibraryWorld world)
        {
            Calls++;
            SeenWorld = world;
            Result = Source.Dispatch(world, Request);
        }
    }

    private sealed class AdapterCapableLibraryClient : ILibraryClient, ILibraryGameCallbackClient
    {
        public readonly List<(LibraryDescriptor Key, Delegate Implementation)> AdapterDeclares = [];
        public LibraryRole LastRole;
        private readonly object _stamp = new();
        private readonly List<object> _roots = [];

        public bool MayReceiveEvent => true;
        public bool TryEnterEvent() => true;
        public void LeaveEvent() { }
        public LibraryWorld Capture() => new(LibraryStatus.Success, _stamp, 1, LibraryRole.Authority);
        public string? Origin => "adapter-test";
        public string? Caller => null;
        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null) => default;
        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key) => default;
        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order) => new(LibraryStatus.Unavailable);
        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Success;

        public LibraryToken<T, R> DeclareGameAdapter<T, R>(LibraryDescriptor key, Delegate implementation)
        {
            AdapterDeclares.Add((key, implementation));
            var inv = new StubInvocation<T, R>(LibraryStatus.Success, (_, req, _, _) =>
            {
                var ans = ((Func<T, LibraryAnswer<R>>)implementation)(req);
                return ans.Status == LibraryStatus.Success ? new(LibraryStatus.Success, ans.Value) : new(ans.Status);
            });
            _roots.Add(inv);
            return new(inv);
        }

        public LibraryStatus RunGameCallback<TCallback>(LibraryRole role, ref TCallback callback)
            where TCallback : struct, ILibraryOwnedCallback
        {
            LastRole = role;
            callback.Invoke(new LibraryWorld(LibraryStatus.Success, _stamp, 1, role));
            return LibraryStatus.Success;
        }
    }

    private static (uint, uint) _staticSeen;
    private static void StaticHandler(uint req, uint rep) => _staticSeen = (req, rep);

    private static (uint, uint) _structLast;
    private struct StructRecorder
    {
        public void Record(uint req, uint rep) => _structLast = (req, rep);
    }

    private sealed class InstanceRecorder
    {
        public (uint, uint) Last;
        public uint OpenValue;
        public void Record(uint req, uint rep) => Last = (req, rep);
        public void RecordOpen(uint rep) => OpenValue = rep;
    }

    private static (uint, uint) _closedNullSeen;
    private static void ClosedStaticHandler(InstanceRecorder? state, uint req, uint rep)
    {
        if (state is not null) state.Record(req, rep);
        else _closedNullSeen = (req, rep);
    }

    private static (object?, object?) _contraSeen;
    private static void ContravariantHandler(object req, object rep) => _contraSeen = (req, rep);

    private static async void AsyncVoidHandler(uint req, uint rep) => await Task.Yield();

    private sealed class SingleUseOriginal<T, R>(Func<T, LibraryAnswer<R>> invoke) : ILibraryOriginal<T, R>
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private int _state;
        public LibraryAnswer<R> Invoke(T request)
        {
            if (Environment.CurrentManagedThreadId != _thread) return default;
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return default;
            return invoke(request);
        }
        public void Close() => Interlocked.Exchange(ref _state, 2);
    }

    private sealed class StubInvocation<T, R>(LibraryStatus status, Func<LibraryWorld, T, R, ILibraryProduct?, LibraryResult<R>> run)
        : ILibraryInvocation<T, R>
    {
        public LibraryStatus CurrentStatus = status;
        public LibraryStatus Status => CurrentStatus;
        public LibraryResult<R> Run(LibraryWorld world, T input, R initial, ILibraryProduct? product = null) =>
            run(world, input, initial, product);
    }

    private sealed class RecordingLibraryClient : ILibraryClient
    {
        public readonly List<(LibraryDescriptor Key, Delegate? Implementation, ILibraryRegistration? Source)> Declares = [];
        public readonly List<LibraryDescriptor> Binds = [];
        public readonly List<(LibraryDescriptor Key, Delegate Handler, PointOrder Order)> Subscribes = [];
        private readonly object _stamp = new();
        private readonly List<object> _roots = [];

        public bool MayReceiveEvent => true;
        public bool TryEnterEvent() => true;
        public void LeaveEvent() { }
        public LibraryWorld Capture() => new(LibraryStatus.Success, _stamp, 1, LibraryRole.Authority);
        public string? Origin => "test";
        public string? Caller => null;

        public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null)
        {
            Declares.Add((key, implementation, source));
            var inv = new StubInvocation<T, R>(LibraryStatus.Success, (_, input, _, _) =>
            {
                if (implementation is Func<T, LibraryAnswer<R>> fn)
                {
                    var ans = fn(input);
                    return ans.Status == LibraryStatus.Success ? new(LibraryStatus.Success, ans.Value) : new(ans.Status);
                }
                return new(LibraryStatus.Success, default!);
            });
            _roots.Add(inv);
            return new(inv);
        }

        public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key)
        {
            Binds.Add(key);
            var inv = new StubInvocation<T, R>(LibraryStatus.Success, (_, input, _, _) =>
            {
                var found = Declares.LastOrDefault(d => d.Key.Id == key.Id).Implementation;
                if (found is Func<T, LibraryAnswer<R>> fn)
                {
                    var ans = fn(input);
                    return ans.Status == LibraryStatus.Success ? new(LibraryStatus.Success, ans.Value) : new(ans.Status);
                }
                return new(LibraryStatus.Unavailable);
            });
            _roots.Add(inv);
            return new(inv);
        }

        public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order)
        {
            Subscribes.Add((key, handler, order));
            var reg = new DummyRegistration();
            _roots.Add(reg);
            return new(reg);
        }

        public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Success;

        private sealed class DummyRegistration : ILibraryRegistration
        {
            private bool _disposed;
            public LibraryStatus Status => _disposed ? LibraryStatus.StaleGeneration : LibraryStatus.Success;
            public void Dispose() => _disposed = true;
        }
    }

    private sealed class SyntheticGameBroker
    {
        private readonly HashSet<string> _callable = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly List<object> _roots = [];
        private long _serial;

        public void AllowCall(string id) => _callable.Add(id);

        public ILibraryClient ClientFor(string owner) => new Client(this, owner);

        private sealed class Entry(string owner, Delegate original)
        {
            public readonly string Owner = owner;
            public readonly Delegate Original = original;
            public readonly List<Hook> Hooks = [];
        }

        private sealed class Hook(Delegate handler, int priority, long serial) : ILibraryRegistration
        {
            public readonly Delegate Handler = handler;
            public readonly int Priority = priority;
            public readonly long Serial = serial;
            public bool Disposed;
            public LibraryStatus Status => Disposed ? LibraryStatus.StaleGeneration : LibraryStatus.Success;
            public void Dispose() => Disposed = true;
        }

        private sealed class Client(SyntheticGameBroker broker, string owner) : ILibraryClient
        {
            private readonly object _stamp = new();
            public bool MayReceiveEvent => true;
            public bool TryEnterEvent() => true;
            public void LeaveEvent() { }
            public LibraryWorld Capture() => new(LibraryStatus.Success, _stamp, 1, LibraryRole.Authority);
            public string? Origin => owner;
            public string? Caller => null;
            public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) => LibraryStatus.Success;

            public LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null)
            {
                var entry = new Entry(owner, implementation!);
                broker._entries[key.Id] = entry;
                var inv = new StubInvocation<T, R>(LibraryStatus.Success, (w, req, _, _) => broker.Run<T, R>(entry, w, _stamp, req));
                broker._roots.Add(inv);
                return new(inv);
            }

            public LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key)
            {
                if (!broker._entries.TryGetValue(key.Id, out var entry)) return new(LibraryStatus.Unavailable);
                if (!broker._callable.Contains(key.Id)) return new(LibraryStatus.UnauthorizedOrigin);
                var inv = new StubInvocation<T, R>(LibraryStatus.Success, (w, req, _, _) => broker.Run<T, R>(entry, w, _stamp, req));
                broker._roots.Add(inv);
                return new(inv);
            }

            public LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order)
            {
                if (!broker._entries.TryGetValue(key.Id, out var entry)) return new(LibraryStatus.Unavailable);
                var hook = new Hook(handler, order.Priority, ++broker._serial);
                entry.Hooks.Add(hook);
                broker._roots.Add(hook);
                return new(hook);
            }
        }

        private LibraryResult<R> Run<T, R>(Entry entry, LibraryWorld world, object expectedStamp, T request)
        {
            if (world.Status != LibraryStatus.Success || !ReferenceEquals(world.Stamp, expectedStamp))
                return new(LibraryStatus.UnauthorizedOrigin);

            var active = entry.Hooks.Where(h => !h.Disposed).ToArray();
            var current = request;
            foreach (var h in active.Where(h => h.Handler is Func<T, LibraryGameChange<T, R>>)
                .OrderByDescending(h => h.Priority).ThenBy(h => h.Serial))
            {
                var change = ((Func<T, LibraryGameChange<T, R>>)h.Handler)(current);
                if (change.Verdict == LibraryGameVerdict.Edit) current = change.Request;
                else if (change.Verdict == LibraryGameVerdict.Cancel)
                {
                    RunObserve(active, current, change.Reply);
                    return new(LibraryStatus.Success, change.Reply);
                }
            }

            var original = (Func<T, LibraryAnswer<R>>)entry.Original;
            LibraryAnswer<R> answer;
            var winningOverride = active.Where(h => h.Handler is Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>)
                .OrderBy(h => h.Serial).LastOrDefault();
            if (winningOverride is not null)
            {
                var gate = new SingleUseOriginal<T, R>(original);
                try { answer = ((Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>)winningOverride.Handler)(current, new(gate)); }
                finally { gate.Close(); }
            }
            else answer = original(current);

            if (answer.Status != LibraryStatus.Success) return new(answer.Status);

            foreach (var h in active.Where(h => h.Handler is LibraryGameAfter<T, R>)
                .OrderBy(h => h.Priority).ThenByDescending(h => h.Serial))
                ((LibraryGameAfter<T, R>)h.Handler)(current, answer.Value);

            RunObserve(active, current, answer.Value);
            return new(LibraryStatus.Success, answer.Value);
        }

        private static void RunObserve<T, R>(Hook[] active, T request, R reply)
        {
            foreach (var h in active.Where(h => h.Handler is LibraryGameObserve<T, R>)
                .OrderByDescending(h => h.Priority).ThenBy(h => h.Serial))
                ((LibraryGameObserve<T, R>)h.Handler)(request, reply);
        }
    }
}
