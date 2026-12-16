// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Kiln;

/// <summary>High-level outcome of dispatching a game-originated invocation through a
/// <see cref="LibraryGameSource{TRequest, TReply}"/>.</summary>
[Experimental("KILNX036")]
public enum LibraryGameDisposition
{
    /// <summary>The library dispatch was not entered (for example off-thread, wrong role, pending, stale,
    /// reentrant or invalid input) or faulted. No library decision was applied.</summary>
    Ignored = 0,

    /// <summary>The library dispatch completed with a validated reply value (from the original, an override
    /// or a before-hook cancellation).</summary>
    Granted = 1,

    /// <summary>The library dispatch completed with a deliberate domain refusal
    /// (<see cref="LibraryStatus.Rejected"/>).</summary>
    Declined = 2,
}

/// <summary>Outcome of routing a game-originated invocation through <see cref="LibraryGameBridge{TRequest, TReply}"/>.</summary>
/// <typeparam name="TReply">Portable reply type declared in the contract.</typeparam>
[Experimental("KILNX036")]
public readonly struct LibraryGameOutcome<TReply>
{
    internal LibraryGameOutcome(
        LibraryGameDisposition disposition,
        bool originalInvoked,
        bool passthrough,
        LibraryResult<TReply> result,
        LibraryAnswer<TReply> originalAnswer = default)
    {
        Disposition = disposition;
        OriginalInvoked = originalInvoked;
        Passthrough = passthrough;
        Result = result;
        OriginalAnswer = originalAnswer;
    }

    /// <summary>Whether the library dispatch granted a value, declined the call, or ignored/did not apply.</summary>
    public LibraryGameDisposition Disposition { get; }

    /// <summary>True when the underlying game original ran once during this invocation.</summary>
    public bool OriginalInvoked { get; }

    /// <summary>True when this invocation was a direct-call passthrough on the same thread (already inside
    /// the adapter's dispatch chain) and bypassed double-dispatch.</summary>
    public bool Passthrough { get; }

    /// <summary>Full underlying library dispatch result (or a synthesized success/refusal for a passthrough).</summary>
    public LibraryResult<TReply> Result { get; }

    /// <summary>Validated answer returned by the underlying game original if it ran; default otherwise.</summary>
    public LibraryAnswer<TReply> OriginalAnswer { get; }

    /// <summary>Stable status code of <see cref="Result"/>.</summary>
    public LibraryStatus Status => Result.Status;

    /// <summary>True when <see cref="Disposition"/> is <see cref="LibraryGameDisposition.Granted"/>.</summary>
    public bool Granted => Disposition == LibraryGameDisposition.Granted;

    /// <summary>True when <see cref="Disposition"/> is <see cref="LibraryGameDisposition.Declined"/>.</summary>
    public bool Declined => Disposition == LibraryGameDisposition.Declined;

    /// <summary>True when <see cref="Disposition"/> is <see cref="LibraryGameDisposition.Ignored"/>.</summary>
    public bool Ignored => Disposition == LibraryGameDisposition.Ignored;

    /// <summary>The validated reply when <see cref="Granted"/> is true; throws otherwise.</summary>
    public TReply Value => Result.Value;

    /// <summary>Reads the granted reply when <see cref="Granted"/> is true.</summary>
    public bool TryGetValue([MaybeNullWhen(false)] out TReply value)
    {
        if (Granted && Result.Succeeded)
        {
            value = Result.Value;
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Reads the accepted reply produced by the underlying game original when it already ran once.</summary>
    public bool TryGetOriginalValue([MaybeNullWhen(false)] out TReply value) =>
        OriginalAnswer.TryGetValue(out value);

    internal static LibraryGameOutcome<TReply> IgnoredResult(
        LibraryStatus status,
        bool originalInvoked = false,
        LibraryAnswer<TReply> originalAnswer = default) =>
        new(LibraryGameDisposition.Ignored, originalInvoked, passthrough: false, new LibraryResult<TReply>(status), originalAnswer);

    internal static LibraryGameOutcome<TReply> FromDispatch(
        LibraryResult<TReply> result,
        bool originalInvoked,
        LibraryAnswer<TReply> originalAnswer)
    {
        var disposition = result.Succeeded
            ? LibraryGameDisposition.Granted
            : result.Status == LibraryStatus.Rejected
                ? LibraryGameDisposition.Declined
                : LibraryGameDisposition.Ignored;
        return new(disposition, originalInvoked, passthrough: false, result, originalAnswer);
    }

    internal static LibraryGameOutcome<TReply> FromPassthrough(LibraryAnswer<TReply> answer)
    {
        if (answer.TryGetValue(out var value))
            return new(LibraryGameDisposition.Granted, originalInvoked: true, passthrough: true, new LibraryResult<TReply>(LibraryStatus.Success, value), answer);
        if (answer.IsRejected())
            return new(LibraryGameDisposition.Declined, originalInvoked: true, passthrough: true, new LibraryResult<TReply>(LibraryStatus.Rejected), answer);
        return new(LibraryGameDisposition.Ignored, originalInvoked: true, passthrough: true, new LibraryResult<TReply>(LibraryStatus.Unavailable), answer);
    }
}

/// <summary>Outcome of attaching a checked <see cref="SigDescriptor"/> to a
/// <see cref="LibraryGameFunction{TRequest, TReply}"/>.</summary>
/// <typeparam name="TRequest">Portable by-value request type.</typeparam>
/// <typeparam name="TReply">Portable by-value reply type.</typeparam>
/// <param name="Ok">True when attached (or accepted pending installation at the next safe tick).</param>
/// <param name="Reason">Refusal explanation when <paramref name="Ok"/> is false; otherwise null.</param>
/// <param name="Adapter">Live adapter handle when <paramref name="Ok"/> is true; otherwise null.</param>
[Experimental("KILNX036")]
public sealed record LibraryGameAttachResult<TRequest, TReply>(
    bool Ok,
    string? Reason,
    LibraryGameAdapter<TRequest, TReply>? Adapter) : IKilnResult
{
    /// <summary>True while the underlying checked typed hook is pending installation at the next safe tick.</summary>
    public bool Pending => Adapter?.HookState == HookRegistrationState.Pending;
}

/// <summary>
/// Author-friendly high-level C# adapters that connect a provider's checked Kiln typed game operation
/// (<see cref="TypedHooks"/> / <see cref="SigDescriptor"/> or a manually adapted checked game callback)
/// to a declared <see cref="LibraryGameFunction{TRequest, TReply}"/> so both real game-originated invocations
/// and direct consumer calls route through the shared <see cref="LibraryGameSource{TRequest, TReply}"/>
/// dispatch chain once without double-dispatch.
/// </summary>
[Experimental("KILNX036")]
public static class LibraryGameAdapter
{
    /// <summary>
    /// Attaches a mod-owned, named, checked <see cref="SigDescriptor"/> (from the provider's shipped
    /// sigdb fragment) to a declared <see cref="LibraryGameFunction{TRequest, TReply}"/> during <see cref="Mod.OnLoad"/>.
    /// Restricts inputs and outputs to portable by-value scalar/tuple types and verifies role, tick thread,
    /// mod ownership and descriptor compatibility fail-closed.
    /// </summary>
    /// <typeparam name="TRequest">Portable by-value scalar or 2..7-element <see cref="ValueTuple"/> matching <paramref name="descriptor"/> arguments.</typeparam>
    /// <typeparam name="TReply">Portable by-value scalar matching <paramref name="descriptor"/> return.</typeparam>
    /// <param name="libraries">The calling provider mod's <see cref="ModContext.Libraries"/>.</param>
    /// <param name="key">Generated <see cref="LibraryGameFunction{TRequest, TReply}"/> contract key owned by this mod.</param>
    /// <param name="descriptor">Mod-owned named <see cref="SigDescriptor"/> (<c>&lt;modId&gt;/&lt;symbol&gt;</c>).</param>
    /// <param name="priority">Priority of the underlying <see cref="TypedHooks.Detour"/> registration. Default is <c>0</c>.</param>
    /// <param name="declinedReturn">Fallback native return value written when a game-originated call is deliberately declined (<see cref="LibraryStatus.Rejected"/>) before the original ran.</param>
    /// <returns>An attach result whose <see cref="LibraryGameAttachResult{TRequest, TReply}.Adapter"/> is also cleaned up automatically on mod unload.</returns>
    [AdvancedApi, AnyThread, RequiresCapability(HooksCaps.Typed)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static LibraryGameAttachResult<TRequest, TReply> Attach<TRequest, TReply>(
        ModLibraries libraries,
        LibraryGameFunction<TRequest, TReply> key,
        SigDescriptor descriptor,
        int priority = 0,
        TReply declinedReturn = default!)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        ArgumentNullException.ThrowIfNull(descriptor);

        const string api = "LibraryGameAdapter.Attach";
        var mod = RequireOwnedLibraries(libraries, Assembly.GetCallingAssembly(), api, out _);
        var contract = LibraryGameContractInfo.Parse(key.Id, key.Contract, mod, api);
        var codec = LibraryGameSigCodec<TRequest, TReply>.Create(descriptor, contract, mod, api);
        if (!codec.IsFiniteReply(declinedReturn))
            throw new ArgumentOutOfRangeException(nameof(declinedReturn), $"{api}: declinedReturn must be a finite value.");

        return LibraryGameAdapter<TRequest, TReply>.Install(mod, libraries, key, descriptor, contract, codec, priority, declinedReturn);
    }

    /// <summary>
    /// Creates a checked callback bridge for a provider-owned <see cref="LibraryGameFunction{TRequest, TReply}"/>
    /// whose engine-originated callback is adapted in C# (for example, wrapping a <c>Kiln.Sigs</c> handler that
    /// translates game context to portable values, or a managed/synthetic normal game callback).
    /// </summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="libraries">The calling provider mod's <see cref="ModContext.Libraries"/>.</param>
    /// <param name="key">Generated <see cref="LibraryGameFunction{TRequest, TReply}"/> contract key owned by this mod.</param>
    /// <param name="directOriginal">Provider-owned original callback invoked for direct consumer <c>TryCall</c> calls.
    /// Required when the contract includes <c>call</c> mode; may be null for hook-only contracts.</param>
    /// <returns>An owner-bound bridge whose lifetime also closes automatically on mod unload.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static LibraryGameBridge<TRequest, TReply> Create<TRequest, TReply>(
        ModLibraries libraries,
        LibraryGameFunction<TRequest, TReply> key,
        Func<TRequest, LibraryAnswer<TReply>>? directOriginal = null)
    {
        ArgumentNullException.ThrowIfNull(libraries);

        const string api = "LibraryGameAdapter.Create";
        var mod = RequireOwnedLibraries(libraries, Assembly.GetCallingAssembly(), api, out var ownerAssembly);
        var contract = LibraryGameContractInfo.Parse(key.Id, key.Contract, mod, api);
        var validRequest = LibraryGamePortableTypes.ValidateAndCompileFiniteness<TRequest>(contract.InputShape, "input", api);
        var validReply = LibraryGamePortableTypes.ValidateAndCompileFiniteness<TReply>(contract.OutputShape, "output", api);

        if (contract.HasCallMode && directOriginal is null)
            throw new ArgumentNullException(nameof(directOriginal), $"{api}: contract '{contract.Id}' allows 'call' mode and requires a directOriginal callback.");

        if (directOriginal is not null)
            VerifyOwnedCallback(directOriginal, mod, ownerAssembly, nameof(directOriginal), api);

        return LibraryGameBridge<TRequest, TReply>.CreateInternal(mod, ownerAssembly, libraries, key, contract, directOriginal, validRequest, validReply);
    }

    internal static ModContext RequireOwnedLibraries(ModLibraries libraries, Assembly callerAssembly, string api, out Assembly? ownerAssembly)
    {
        var mod = HooksGate.RequireMod(api);
        HooksGate.RequireOpen(api, mod);
        if (!ReferenceEquals(libraries, mod.Libraries))
            throw new InvalidOperationException($"{api}: the supplied ModLibraries does not belong to mod '{mod.Info.Id}'.");
        if (ModAttribution.FlowedMod is { } flowed && !ReferenceEquals(flowed, mod))
            throw new InvalidOperationException($"{api}: active attribution belongs to mod '{flowed.Info.Id}', not '{mod.Info.Id}'.");
        var callerOwner = ModContext.OwnerOfAssembly(callerAssembly);
        if (callerOwner is not null && !ReferenceEquals(callerOwner, mod))
            throw new InvalidOperationException($"{api}: calling assembly belongs to mod '{callerOwner.Info.Id}', not '{mod.Info.Id}'.");
        var callerAlc = AssemblyLoadContext.GetLoadContext(callerAssembly);
        if (callerAlc is { IsCollectible: true } && !ReferenceEquals(callerOwner, mod))
            throw new InvalidOperationException($"{api}: calling assembly does not belong to live mod '{mod.Info.Id}'.");
        ownerAssembly = ReferenceEquals(callerOwner, mod) ? callerAssembly : null;
        return mod;
    }

    internal static bool IsOwnedCallback(Delegate callback, ModContext owner, Assembly? ownerAssembly, out string? reason)
    {
        if (callback.GetInvocationList().Length != 1)
        {
            reason = "callback must be a single-invocation delegate";
            return false;
        }
        if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
        {
            reason = "callback must be synchronous (async state machine delegates are not permitted)";
            return false;
        }

        var methodAsm = callback.Method.Module.Assembly;
        if (ownerAssembly is not null && !ReferenceEquals(methodAsm, ownerAssembly))
        {
            reason = $"callback method assembly does not match mod '{owner.Info.Id}'";
            return false;
        }
        var methodOwner = ModContext.OwnerOf(callback);
        if (methodOwner is not null && !ReferenceEquals(methodOwner, owner))
        {
            reason = $"callback method belongs to mod '{methodOwner.Info.Id}', not '{owner.Info.Id}'";
            return false;
        }
        var methodAlc = AssemblyLoadContext.GetLoadContext(methodAsm);
        if (methodAlc is { IsCollectible: true } && !ReferenceEquals(ModContext.OwnerOfAssembly(methodAsm), owner))
        {
            reason = $"callback method assembly does not belong to live mod '{owner.Info.Id}'";
            return false;
        }

        if (callback.Target is { } target)
        {
            var targetAsm = target.GetType().Assembly;
            if (ownerAssembly is not null && !ReferenceEquals(targetAsm, ownerAssembly))
            {
                reason = $"callback target assembly does not match mod '{owner.Info.Id}'";
                return false;
            }
            var targetOwner = ModContext.OwnerOfAssembly(targetAsm);
            if (targetOwner is not null && !ReferenceEquals(targetOwner, owner))
            {
                reason = $"callback target belongs to mod '{targetOwner.Info.Id}', not '{owner.Info.Id}'";
                return false;
            }
            var targetAlc = AssemblyLoadContext.GetLoadContext(targetAsm);
            if (targetAlc is { IsCollectible: true } && !ReferenceEquals(targetOwner, owner))
            {
                reason = $"callback target assembly does not belong to live mod '{owner.Info.Id}'";
                return false;
            }
            if (methodAlc is { IsCollectible: true } && !ReferenceEquals(targetAsm, methodAsm))
            {
                reason = $"callback target assembly does not match owner assembly of mod '{owner.Info.Id}'";
                return false;
            }
        }

        reason = null;
        return true;
    }

    internal static void VerifyOwnedCallback(Delegate callback, ModContext owner, Assembly? ownerAssembly, string paramName, string api)
    {
        if (callback.GetInvocationList().Length != 1 ||
            callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
            throw new ArgumentException($"{api}: {paramName} must be a single synchronous callback.", paramName);

        if (!IsOwnedCallback(callback, owner, ownerAssembly, out var reason))
            throw new InvalidOperationException($"{api}: {paramName} failed ownership verification ({reason}).");
    }

    // For real typed-detour callbacks (which can fire during the game's sim step between Kiln's Pre/Post
    // on a hosted or remote client, where Game.IsTickThread is temporarily false), reject observation,
    // task execution scopes and menu hops up front and let the host's RunGameCallback verify the live
    // core session, OnWorldThread(kind), published epoch, role, process and owning Pre thread ID.
    internal static bool IsEligibleDetourPhase(LibraryRole role) =>
        !LibraryExecution.InObservation &&
        TaskExecutionScope.Current is null &&
        !TaskExecutionScope.InMenuHop &&
        role is LibraryRole.Authority or LibraryRole.Client;

    // For public/manual DispatchFromGame callbacks, require the standard verified tick thread up front.
    internal static bool IsEligibleThread(LibraryRole role)
    {
        if (LibraryExecution.InObservation || TaskExecutionScope.Current is not null || TaskExecutionScope.InMenuHop || !Game.IsTickThread)
            return false;
        if (role == LibraryRole.Authority && !Backend.Current.OnServerWorldThread)
            return false;
        return role is LibraryRole.Authority or LibraryRole.Client;
    }

    private struct OwnedDispatchCallback<TRequest, TReply>(
        LibraryGameSource<TRequest, TReply> source,
        LibraryRole expectedRole,
        TRequest request) : ILibraryOwnedCallback
    {
        public LibraryResult<TReply> Result;
        public LibraryStatus WorldError;
        public bool Dispatched;

        public void Invoke(LibraryWorld world)
        {
            if (world.Status != LibraryStatus.Success)
            {
                WorldError = world.Status;
                return;
            }
            if (world.Role != expectedRole)
            {
                WorldError = LibraryStatus.WrongRole;
                return;
            }
            Dispatched = true;
            Result = source.Dispatch(world, request);
        }
    }

    internal static LibraryStatus DispatchOwned<TRequest, TReply>(
        ModContext owner,
        LibraryRole role,
        LibraryGameSource<TRequest, TReply> source,
        TRequest request,
        out LibraryResult<TReply> result)
    {
        var callback = new OwnedDispatchCallback<TRequest, TReply>(source, role, request);
        var status = owner.Libraries.RunGameCallback(role, ref callback);
        if (status != LibraryStatus.Success)
        {
            result = new LibraryResult<TReply>(status);
            return status;
        }
        if (!callback.Dispatched)
        {
            var err = callback.WorldError != LibraryStatus.Unavailable ? callback.WorldError : LibraryStatus.Unavailable;
            result = new LibraryResult<TReply>(err);
            return err;
        }
        result = callback.Result;
        return LibraryStatus.Success;
    }
}

internal static class LibraryGameThreadState
{
    internal sealed class DirectPassthroughNode
    {
        public required object Owner;
        public bool Consumed;
        public DirectPassthroughNode? Previous;
    }

    internal sealed class SigEngineScopeNode
    {
        public required object Owner;
        public SigCallScope CallScope;
        public bool OriginalConsumed;
        public bool OriginalInvoked;
        public bool HasSavedReturn;
        public ulong SavedReturnRaw;
        public SigEngineScopeNode? Previous;
    }

    [ThreadStatic] private static DirectPassthroughNode? t_passthrough;
    [ThreadStatic] private static SigEngineScopeNode? t_sigScope;

    public static DirectPassthroughNode PushPassthrough(object owner)
    {
        var node = new DirectPassthroughNode { Owner = owner, Previous = t_passthrough };
        t_passthrough = node;
        return node;
    }

    public static void PopPassthrough(DirectPassthroughNode node)
    {
        t_passthrough = node.Previous;
        node.Previous = null;
    }

    public static bool TryConsumePassthrough(object owner)
    {
        for (var cur = t_passthrough; cur is not null; cur = cur.Previous)
        {
            if (ReferenceEquals(cur.Owner, owner))
            {
                if (cur.Consumed) return false;
                cur.Consumed = true;
                return true;
            }
        }
        return false;
    }

    public static SigEngineScopeNode PushSigScope(object owner, SigCallScope callScope)
    {
        var node = new SigEngineScopeNode { Owner = owner, CallScope = callScope, Previous = t_sigScope };
        t_sigScope = node;
        return node;
    }

    public static void PopSigScope(SigEngineScopeNode node)
    {
        node.CallScope = default;
        t_sigScope = node.Previous;
        node.Previous = null;
    }

    public static SigEngineScopeNode? FindActiveSigScope(object owner)
    {
        for (var cur = t_sigScope; cur is not null; cur = cur.Previous)
        {
            if (ReferenceEquals(cur.Owner, owner) && cur.CallScope.IsValid)
                return cur;
        }
        return null;
    }
}

/// <summary>
/// Live adapter linking a mod-owned checked <see cref="SigDescriptor"/> (<see cref="TypedHooks"/>) to a
/// <see cref="LibraryGameSource{TRequest, TReply}"/>. Disposing removes the typed hook and closes admission;
/// unloading the owning mod performs the same teardown automatically.
/// </summary>
/// <typeparam name="TRequest">Portable by-value request type.</typeparam>
/// <typeparam name="TReply">Portable by-value reply type.</typeparam>
[Experimental("KILNX036")]
public sealed unsafe class LibraryGameAdapter<TRequest, TReply> : IDisposable
{
    private readonly ModContext _mod;
    private readonly SigDescriptor _sig;
    private readonly LibraryGameSigCodec<TRequest, TReply> _codec;
    private readonly TReply _declinedReturn;
    private HookHandle? _hook;
    private LibraryGameSource<TRequest, TReply> _source;
    private int _ready;
    private int _closed;
    private int _unavailableLogged;

    private LibraryGameAdapter(
        ModContext mod,
        string id,
        LibraryRole role,
        SigDescriptor sig,
        LibraryGameSigCodec<TRequest, TReply> codec,
        TReply declinedReturn)
    {
        _mod = mod;
        Id = id;
        Role = role;
        _sig = sig;
        _codec = codec;
        _declinedReturn = declinedReturn;
    }

    /// <summary>Provider-qualified community library member ID (for example <c>"orchard:api.harvest"</c>).</summary>
    public string Id { get; }

    /// <summary>Mod-owned sigdb symbol backing this adapter (for example <c>"orchard/Harvest"</c>).</summary>
    public string Symbol => _sig.Symbol;

    /// <summary>Declared execution role for this game function (<see cref="LibraryRole.Authority"/> or <see cref="LibraryRole.Client"/>).</summary>
    public LibraryRole Role { get; }

    /// <summary>Current installation state of the underlying checked typed hook.</summary>
    public HookRegistrationState HookState => Volatile.Read(ref _closed) != 0
        ? HookRegistrationState.Removed
        : _hook?.State ?? HookRegistrationState.Removed;

    /// <summary>Refusal reason if a pending checked typed hook installation was refused at a later safe tick.</summary>
    public string? HookReason => _hook?.Reason;

    /// <summary>Current availability of the underlying <see cref="LibraryGameSource{TRequest, TReply}"/>.</summary>
    public LibraryStatus Status => Volatile.Read(ref _closed) != 0 ? LibraryStatus.StaleGeneration : _source.Status;

    /// <summary>Human-readable explanation of <see cref="Status"/>.</summary>
    public string Reason => Volatile.Read(ref _closed) != 0
        ? LibraryReasons.Text(LibraryStatus.StaleGeneration)
        : _source.Reason;

    /// <summary>Dispatches an owner-initiated call through the shared <see cref="LibraryGameSource{TRequest, TReply}"/> chain.
    /// Rejects calls from other mods or after disposal.</summary>
    public LibraryResult<TReply> Dispatch(LibraryWorld world, TRequest request)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _ready) == 0)
            return new(LibraryStatus.StaleGeneration);
        if (!ReferenceEquals(ModContext.CurrentMod, _mod))
            return new(LibraryStatus.UnauthorizedOrigin);
        if (ModAttribution.FlowedMod is { } flowed && !ReferenceEquals(flowed, _mod))
            return new(LibraryStatus.UnauthorizedOrigin);
        return _source.Dispatch(world, request);
    }

    /// <summary>Closes this adapter and removes its underlying typed hook. Safe to call repeatedly.</summary>
    public void Dispose() => Close();

    internal static LibraryGameAttachResult<TRequest, TReply> Install(
        ModContext mod,
        ModLibraries libraries,
        LibraryGameFunction<TRequest, TReply> key,
        SigDescriptor sig,
        LibraryGameContractInfo contract,
        LibraryGameSigCodec<TRequest, TReply> codec,
        int priority,
        TReply declinedReturn)
    {
        var adapter = new LibraryGameAdapter<TRequest, TReply>(mod, contract.Id, contract.Role, sig, codec, declinedReturn);
        var hookResult = TypedHooks.Detour(sig, adapter.OnDetour, priority);
        if (!hookResult.Ok)
            return new(false, hookResult.Reason ?? $"typed hook on '{sig.Symbol}' was refused", null);

        adapter._hook = hookResult.Handle;
        try
        {
            adapter._source = libraries.DefineGameAdapter(key, adapter.InvokeOriginal);
        }
        catch
        {
            adapter.Close();
            throw;
        }

        mod.UnloadStarting += adapter.OnUnloadStarting;
        mod.Retiring += adapter.Close;
        if (!mod.Alive || mod.Unloading)
        {
            adapter.Close();
            throw !mod.Alive
                ? HooksGate.Retired("LibraryGameAdapter.Attach", mod)
                : HooksGate.Unloading("LibraryGameAdapter.Attach", mod);
        }

        Volatile.Write(ref adapter._ready, 1);
        return new(true, null, adapter);
    }

    private string? OnUnloadStarting()
    {
        Close();
        return null;
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Volatile.Write(ref _ready, 0);
        var hook = Interlocked.Exchange(ref _hook, null);
        hook?.Remove();
    }

    // Real game-originated invocation entering through TypedHooks.Detour (and direct-call passthrough).
    private void OnDetour(SigCall call)
    {
        // Direct consumer TryCall -> InvokeOriginal -> TypedHooks.Invoke re-enters this detour on the same
        // thread. Consume the one-shot guard and fall through so the original executes once without double-dispatch.
        if (LibraryGameThreadState.TryConsumePassthrough(this))
            return;

        if (Volatile.Read(ref _ready) == 0 || Volatile.Read(ref _closed) != 0 || !_mod.Alive || _mod.Unloading)
            return;

        if (!ReferenceEquals(ModContext.CurrentMod, _mod) || !LibraryGameAdapter.IsEligibleDetourPhase(Role))
            return;

        var savedArgs = stackalloc ulong[LibraryGameSigCodec<TRequest, TReply>.MaxArgs];
        if (!_codec.ReadRequest(call, savedArgs, out var request))
            return;

        var scope = LibraryGameThreadState.PushSigScope(this, call.CaptureScope());
        LibraryStatus entryStatus;
        LibraryResult<TReply> result;
        try
        {
            entryStatus = LibraryGameAdapter.DispatchOwned(_mod, Role, _source, request, out result);
        }
        finally
        {
            LibraryGameThreadState.PopSigScope(scope);
        }

        if (entryStatus == LibraryStatus.Success && result.Succeeded)
        {
            _codec.WriteReturn(call, result.Value);
            if (!call.OriginalCalled)
                call.Skip();
            return;
        }

        if (entryStatus == LibraryStatus.Success && result.Status == LibraryStatus.Rejected)
        {
            if (call.OriginalCalled)
            {
                if (scope.HasSavedReturn)
                    _codec.WriteRawReturn(call, scope.SavedReturnRaw);
            }
            else
            {
                _codec.WriteReturn(call, _declinedReturn);
                call.Skip();
            }
            return;
        }

        // Ignored (NeverEntered) or faulted (Uncertain): preserve once-only original semantics.
        if (call.OriginalCalled)
        {
            if (scope.HasSavedReturn)
                _codec.WriteRawReturn(call, scope.SavedReturnRaw);
        }
        else
        {
            _codec.WriteRawArgs(call, savedArgs);
        }
    }

    // Registered as the provider original in LibraryGameSource. Runs either inside an active engine-call
    // scope (calling SigCall.CallOriginal once) or on a direct consumer/owner call (calling TypedHooks.Invoke once).
    private LibraryAnswer<TReply> InvokeOriginal(TRequest request)
    {
        var scope = LibraryGameThreadState.FindActiveSigScope(this);
        if (scope is not null)
        {
            if (scope.OriginalConsumed)
                return LibraryAnswer<TReply>.Reject();

            var activeCall = scope.CallScope.Bind();
            if (activeCall.OriginalCalled)
            {
                scope.OriginalConsumed = true;
                scope.OriginalInvoked = true;
                return LibraryAnswer<TReply>.Reject();
            }

            if (!_codec.WriteRequest(activeCall, request))
                return LibraryAnswer<TReply>.Reject();

            scope.OriginalConsumed = true;
            activeCall.CallOriginal();
            scope.OriginalInvoked = activeCall.OriginalCalled;
            if (!scope.OriginalInvoked)
                return LibraryAnswer<TReply>.Reject();

            var raw = _codec.ReadRawReturn(activeCall);
            scope.SavedReturnRaw = raw;
            scope.HasSavedReturn = true;
            return _codec.DecodeReturn(raw, out var reply)
                ? LibraryAnswer<TReply>.Accept(reply)
                : LibraryAnswer<TReply>.Reject();
        }

        // Direct call path (consumer TryCall or owner Dispatch without an active native SigCall).
        if (Volatile.Read(ref _closed) != 0 || !_mod.Alive || _mod.Unloading)
            return LibraryAnswer<TReply>.Reject();
        if (HookState == HookRegistrationState.Refused || _sig.Invoke == SigInvoke.None)
            return LibraryAnswer<TReply>.Reject();

        var frame = default(SigFrame);
        if (!_codec.WriteFrame(ref frame, request))
            return LibraryAnswer<TReply>.Reject();

        var passthrough = LibraryGameThreadState.PushPassthrough(this);
        try
        {
            TypedHooks.Invoke(_sig, ref frame);
        }
        catch (KilnUnavailableException ex)
        {
            if (Interlocked.Exchange(ref _unavailableLogged, 1) == 0)
            {
                try { _mod.Log.Warn($"library game adapter '{Id}' ({_sig.Symbol}): direct invoke unavailable: {ex.Message}"); }
                catch { /* logging must not mask refusal */ }
            }
            return LibraryAnswer<TReply>.Reject();
        }
        finally
        {
            LibraryGameThreadState.PopPassthrough(passthrough);
        }

        return _codec.ReadFrameReturn(in frame, out var directReply)
            ? LibraryAnswer<TReply>.Accept(directReply)
            : LibraryAnswer<TReply>.Reject();
    }
}

/// <summary>
/// Checked callback bridge connecting a manually adapted or synthetic provider-owned game callback to a
/// <see cref="LibraryGameSource{TRequest, TReply}"/>. Enforces verified role/thread, portable values,
/// at-most-once original execution, direct-call double-dispatch prevention and automatic unload cleanup.
/// </summary>
/// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
/// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
[Experimental("KILNX036")]
public sealed class LibraryGameBridge<TRequest, TReply> : IDisposable
{
    private sealed class BridgeScopeNode
    {
        public required LibraryGameBridge<TRequest, TReply> Owner;
        public Func<TRequest, LibraryAnswer<TReply>>? InvokeOriginal;
        public bool OriginalConsumed;
        public bool OriginalInvoked;
        public LibraryAnswer<TReply> OriginalAnswer;
        public BridgeScopeNode? Previous;
    }

    [ThreadStatic] private static BridgeScopeNode? t_bridgeScope;

    private readonly ModContext _mod;
    private readonly Assembly? _ownerAssembly;
    private readonly Func<TRequest, bool> _validRequest;
    private readonly Func<TReply, bool> _validReply;
    private Func<TRequest, LibraryAnswer<TReply>>? _directOriginal;
    private LibraryGameSource<TRequest, TReply> _source;
    private int _ready;
    private int _closed;

    private LibraryGameBridge(
        ModContext mod,
        Assembly? ownerAssembly,
        string id,
        LibraryRole role,
        Func<TRequest, LibraryAnswer<TReply>>? directOriginal,
        Func<TRequest, bool> validRequest,
        Func<TReply, bool> validReply)
    {
        _mod = mod;
        _ownerAssembly = ownerAssembly;
        Id = id;
        Role = role;
        _directOriginal = directOriginal;
        _validRequest = validRequest;
        _validReply = validReply;
    }

    /// <summary>Provider-qualified community library member ID.</summary>
    public string Id { get; }

    /// <summary>Declared execution role for this game function.</summary>
    public LibraryRole Role { get; }

    /// <summary>Current availability of the underlying <see cref="LibraryGameSource{TRequest, TReply}"/>.</summary>
    public LibraryStatus Status => Volatile.Read(ref _closed) != 0 ? LibraryStatus.StaleGeneration : _source.Status;

    /// <summary>Human-readable explanation of <see cref="Status"/>.</summary>
    public string Reason => Volatile.Read(ref _closed) != 0
        ? LibraryReasons.Text(LibraryStatus.StaleGeneration)
        : _source.Reason;

    /// <summary>
    /// Routes a game-originated invocation through the shared <see cref="LibraryGameSource{TRequest, TReply}"/>
    /// chain once, invoking <paramref name="invokeOriginal"/> at most once if not cancelled or bypassed by an override.
    /// If this callback was reached as a result of a direct call through this same bridge on the same thread,
    /// invokes <paramref name="invokeOriginal"/> directly once without double-dispatching.
    /// </summary>
    public LibraryGameOutcome<TReply> DispatchFromGame(
        TRequest request,
        Func<TRequest, LibraryAnswer<TReply>> invokeOriginal)
    {
        ArgumentNullException.ThrowIfNull(invokeOriginal);

        if (!LibraryGameAdapter.IsOwnedCallback(invokeOriginal, _mod, _ownerAssembly, out _))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.UnauthorizedOrigin);

        if (LibraryGameThreadState.TryConsumePassthrough(this))
        {
            if (!_validRequest(request))
                return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.InvalidRequest);
            var direct = invokeOriginal(request);
            if (direct.TryGetValue(out var directVal) && !_validReply(directVal))
                return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.InvalidResponse, originalInvoked: true);
            return LibraryGameOutcome<TReply>.FromPassthrough(direct);
        }

        if (Volatile.Read(ref _ready) == 0 || Volatile.Read(ref _closed) != 0 || !_mod.Alive || _mod.Unloading)
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.StaleGeneration);

        if (!ReferenceEquals(ModContext.CurrentMod, _mod))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.UnauthorizedOrigin);

        if (ModAttribution.FlowedMod is { } flowed && !ReferenceEquals(flowed, _mod))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.UnauthorizedOrigin);

        if (!LibraryGameAdapter.IsEligibleThread(Role))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.WrongThread);

        if (!_validRequest(request))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.InvalidRequest);

        var scope = new BridgeScopeNode
        {
            Owner = this,
            InvokeOriginal = invokeOriginal,
            Previous = t_bridgeScope,
        };
        t_bridgeScope = scope;
        try
        {
            var entryStatus = LibraryGameAdapter.DispatchOwned(_mod, Role, _source, request, out var result);
            if (entryStatus != LibraryStatus.Success)
                return LibraryGameOutcome<TReply>.IgnoredResult(entryStatus, scope.OriginalInvoked, scope.OriginalAnswer);
            return LibraryGameOutcome<TReply>.FromDispatch(result, scope.OriginalInvoked, scope.OriginalAnswer);
        }
        finally
        {
            scope.InvokeOriginal = null;
            t_bridgeScope = scope.Previous;
            scope.Previous = null;
        }
    }

    /// <summary>Dispatches an owner-initiated call through the shared <see cref="LibraryGameSource{TRequest, TReply}"/> chain.</summary>
    public LibraryResult<TReply> Dispatch(LibraryWorld world, TRequest request)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _ready) == 0)
            return new(LibraryStatus.StaleGeneration);
        if (!ReferenceEquals(ModContext.CurrentMod, _mod))
            return new(LibraryStatus.UnauthorizedOrigin);
        if (ModAttribution.FlowedMod is { } flowed && !ReferenceEquals(flowed, _mod))
            return new(LibraryStatus.UnauthorizedOrigin);
        return _source.Dispatch(world, request);
    }

    /// <summary>Closes this bridge and releases its callback references. Safe to call repeatedly.</summary>
    public void Dispose() => Close();

    internal static LibraryGameBridge<TRequest, TReply> CreateInternal(
        ModContext mod,
        Assembly? ownerAssembly,
        ModLibraries libraries,
        LibraryGameFunction<TRequest, TReply> key,
        LibraryGameContractInfo contract,
        Func<TRequest, LibraryAnswer<TReply>>? directOriginal,
        Func<TRequest, bool> validRequest,
        Func<TReply, bool> validReply)
    {
        var bridge = new LibraryGameBridge<TRequest, TReply>(mod, ownerAssembly, contract.Id, contract.Role, directOriginal, validRequest, validReply);
        bridge._source = libraries.DefineGameAdapter(key, bridge.InvokeOriginal);
        mod.UnloadStarting += bridge.OnUnloadStarting;
        mod.Retiring += bridge.Close;
        if (!mod.Alive || mod.Unloading)
        {
            bridge.Close();
            throw !mod.Alive
                ? HooksGate.Retired("LibraryGameAdapter.Create", mod)
                : HooksGate.Unloading("LibraryGameAdapter.Create", mod);
        }

        Volatile.Write(ref bridge._ready, 1);
        return bridge;
    }

    private string? OnUnloadStarting()
    {
        Close();
        return null;
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Volatile.Write(ref _ready, 0);
        Volatile.Write(ref _directOriginal, null);
    }

    private BridgeScopeNode? FindActiveScope()
    {
        for (var cur = t_bridgeScope; cur is not null; cur = cur.Previous)
        {
            if (ReferenceEquals(cur.Owner, this) && cur.InvokeOriginal is not null)
                return cur;
        }
        return null;
    }

    private LibraryAnswer<TReply> InvokeOriginal(TRequest request)
    {
        var scope = FindActiveScope();
        if (scope is not null)
        {
            if (scope.OriginalConsumed || !_validRequest(request))
                return LibraryAnswer<TReply>.Reject();

            scope.OriginalConsumed = true;
            var answer = scope.InvokeOriginal!(request);
            scope.OriginalInvoked = true;
            if (answer.TryGetValue(out var val) && !_validReply(val))
                return LibraryAnswer<TReply>.Reject();
            scope.OriginalAnswer = answer;
            return answer;
        }

        if (Volatile.Read(ref _closed) != 0 || !_mod.Alive || _mod.Unloading || !_validRequest(request))
            return LibraryAnswer<TReply>.Reject();

        var direct = Volatile.Read(ref _directOriginal);
        if (direct is null)
            return LibraryAnswer<TReply>.Reject();

        var passthrough = LibraryGameThreadState.PushPassthrough(this);
        try
        {
            var answer = direct(request);
            if (answer.TryGetValue(out var val) && !_validReply(val))
                return LibraryAnswer<TReply>.Reject();
            return answer;
        }
        finally
        {
            LibraryGameThreadState.PopPassthrough(passthrough);
        }
    }
}
