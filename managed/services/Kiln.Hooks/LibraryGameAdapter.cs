// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Kiln;

/// <summary>High-level outcome of dispatching a game-originated invocation through a
/// <see cref="LibraryGameSource{TRequest, TReply}"/>.</summary>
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
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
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
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static LibraryGameBridge<TRequest, TReply> Create<TRequest, TReply>(
        ModLibraries libraries,
        LibraryGameFunction<TRequest, TReply> key,
        Func<TRequest, LibraryAnswer<TReply>>? directOriginal = null)
    {
        ArgumentNullException.ThrowIfNull(libraries);

        const string api = "LibraryGameAdapter.Create";
        var mod = RequireOwnedLibraries(libraries, Assembly.GetCallingAssembly(), api, out var ownerAssembly);
        var contract = LibraryGameContractInfo.Parse(key.Id, key.Contract, mod, api);
        var validRequest = LibraryGamePortableTypes.ValidateAndCompile<TRequest>(contract.InputShape, "input", api);
        var validReply = LibraryGamePortableTypes.ValidateAndCompile<TReply>(contract.OutputShape, "output", api);

        if (contract.HasCallMode && directOriginal is null)
            throw new ArgumentNullException(nameof(directOriginal), $"{api}: contract '{contract.Id}' allows 'call' mode and requires a directOriginal callback.");

        if (directOriginal is not null)
        {
            VerifyOwnedCallback(directOriginal, mod, ownerAssembly, nameof(directOriginal), api);
            if (ownerAssembly is null)
            {
                var methodAsm = directOriginal.Method.Module.Assembly;
                if (ReferenceEquals(ModContext.OwnerOfAssembly(methodAsm), mod))
                    ownerAssembly = methodAsm;
            }
        }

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
        if (!callback.HasSingleTarget)
        {
            reason = "callback must be a single-invocation delegate";
            return false;
        }
        if (callback.Target is Delegate)
        {
            reason = "callback must not wrap another delegate";
            return false;
        }
        if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
        {
            reason = "callback must be synchronous (async state machine delegates are not permitted)";
            return false;
        }

        var methodAsm = callback.Method.Module.Assembly;
        if (methodAsm.IsDynamic ||
            ReferenceEquals(methodAsm, typeof(object).Assembly) ||
            ReferenceEquals(methodAsm, typeof(ModContext).Assembly) ||
            ReferenceEquals(methodAsm, typeof(LibraryGameAdapter).Assembly))
        {
            reason = $"callback method assembly '{methodAsm.GetName().Name}' is not a mod assembly";
            return false;
        }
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
        if (!callback.HasSingleTarget ||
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
        if (LibraryExecution.InObservation || SliceGuard.Depth > 0 || TaskExecutionScope.Current is not null || TaskExecutionScope.InMenuHop || !Game.IsTickThread)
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
    private const int InitialCapacity = 8;

    private struct PassthroughSlot
    {
        public object? Owner;
        public bool Consumed;
    }

    private struct SigScopeSlot
    {
        public object? Owner;
        public SigCallScope CallScope;
        public bool OriginalConsumed;
        public bool OriginalInvoked;
        public bool HasSavedReturn;
        public ulong SavedReturnRaw;
    }

    [ThreadStatic] private static PassthroughSlot[]? t_passthrough;
    [ThreadStatic] private static int t_passthroughCount;
    [ThreadStatic] private static SigScopeSlot[]? t_sigScopes;
    [ThreadStatic] private static int t_sigScopeCount;

    public static int PushPassthrough(object owner)
    {
        var idx = t_passthroughCount;
        var slots = t_passthrough;
        if (slots is null || idx >= slots.Length)
        {
            Array.Resize(ref slots, slots is null ? InitialCapacity : slots.Length * 2);
            t_passthrough = slots;
        }
        slots[idx] = new PassthroughSlot { Owner = owner, Consumed = false };
        t_passthroughCount = idx + 1;
        return idx;
    }

    public static void PopPassthrough(int idx)
    {
        var slots = t_passthrough;
        if (slots is not null && (uint)idx < (uint)slots.Length)
            slots[idx] = default;
        t_passthroughCount = idx;
    }

    public static bool TryConsumePassthrough(object owner)
    {
        var slots = t_passthrough;
        if (slots is null) return false;
        for (var i = t_passthroughCount - 1; i >= 0; i--)
        {
            ref var slot = ref slots[i];
            if (ReferenceEquals(slot.Owner, owner))
            {
                if (slot.Consumed) return false;
                slot.Consumed = true;
                return true;
            }
        }
        return false;
    }

    public static int PushSigScope(object owner, SigCallScope callScope)
    {
        var idx = t_sigScopeCount;
        var slots = t_sigScopes;
        if (slots is null || idx >= slots.Length)
        {
            Array.Resize(ref slots, slots is null ? InitialCapacity : slots.Length * 2);
            t_sigScopes = slots;
        }
        slots[idx] = new SigScopeSlot { Owner = owner, CallScope = callScope };
        t_sigScopeCount = idx + 1;
        return idx;
    }

    public static void PopSigScope(int idx, out bool hasSavedReturn, out ulong savedReturnRaw)
    {
        var slots = t_sigScopes;
        if (slots is not null && (uint)idx < (uint)slots.Length)
        {
            hasSavedReturn = slots[idx].HasSavedReturn;
            savedReturnRaw = slots[idx].SavedReturnRaw;
            slots[idx] = default;
        }
        else
        {
            hasSavedReturn = false;
            savedReturnRaw = 0;
        }
        t_sigScopeCount = idx;
    }

    public static int FindActiveSigScope(object owner)
    {
        var slots = t_sigScopes;
        if (slots is null) return -1;
        for (var i = t_sigScopeCount - 1; i >= 0; i--)
        {
            if (ReferenceEquals(slots[i].Owner, owner) && slots[i].CallScope.IsValid)
                return i;
        }
        return -1;
    }

    public static bool IsSigOriginalConsumed(int idx) => t_sigScopes![idx].OriginalConsumed;
    public static SigCallScope GetSigCallScope(int idx) => t_sigScopes![idx].CallScope;
    public static void MarkSigOriginalConsumed(int idx, bool invoked = false)
    {
        ref var slot = ref t_sigScopes![idx];
        slot.OriginalConsumed = true;
        if (invoked) slot.OriginalInvoked = true;
    }
    public static void RecordSigOriginalInvoked(int idx, bool invoked) => t_sigScopes![idx].OriginalInvoked = invoked;
    public static void RecordSigSavedReturn(int idx, ulong raw)
    {
        ref var slot = ref t_sigScopes![idx];
        slot.SavedReturnRaw = raw;
        slot.HasSavedReturn = true;
    }
}

/// <summary>
/// Live adapter linking a mod-owned checked <see cref="SigDescriptor"/> (<see cref="TypedHooks"/>) to a
/// <see cref="LibraryGameSource{TRequest, TReply}"/>. Disposing removes the typed hook and closes admission;
/// unloading the owning mod performs the same teardown automatically.
/// </summary>
/// <typeparam name="TRequest">Portable by-value request type.</typeparam>
/// <typeparam name="TReply">Portable by-value reply type.</typeparam>
public sealed unsafe class LibraryGameAdapter<TRequest, TReply> : IDisposable, ILibraryGameAdapterNotifier
{
    private readonly ModContext _mod;
    private readonly SigDescriptor _sig;
    private readonly LibraryGameSigCodec<TRequest, TReply> _codec;
    private readonly TReply _declinedReturn;
    private readonly Func<string?> _onUnloadStarting;
    private readonly Action _onRetire;
    private HookHandle? _hook;
    private LibraryGameSource<TRequest, TReply> _source;
    private Action? _stateObserver;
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
        _onUnloadStarting = OnUnloadStarting;
        _onRetire = Close;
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

    LibraryStatus ILibraryGameAdapterState.RegistrationStatus => RegistrationStatus;
    void ILibraryGameAdapterNotifier.SetStateObserver(Action? observer) => Volatile.Write(ref _stateObserver, observer);

    private void NotifyStateChanged()
    {
        try { Volatile.Read(ref _stateObserver)?.Invoke(); }
        catch { /* observer must not disrupt adapter lifecycle */ }
    }

    private LibraryStatus RegistrationStatus => HookState switch
    {
        HookRegistrationState.Installed => LibraryStatus.Success,
        HookRegistrationState.Pending => LibraryStatus.Pending,
        HookRegistrationState.Removed => LibraryStatus.StaleGeneration,
        _ => LibraryStatus.Unavailable,
    };

    /// <summary>Current availability of this adapter and its underlying <see cref="LibraryGameSource{TRequest, TReply}"/>.</summary>
    public LibraryStatus Status
    {
        get
        {
            if (Volatile.Read(ref _closed) != 0)
                return LibraryStatus.StaleGeneration;
            var sourceStatus = _source.Status;
            if (sourceStatus is LibraryStatus.StaleGeneration or LibraryStatus.Unavailable)
                return sourceStatus;
            var registration = RegistrationStatus;
            return registration == LibraryStatus.Success ? sourceStatus : registration;
        }
    }

    /// <summary>Human-readable explanation of <see cref="Status"/>.</summary>
    public string Reason
    {
        get
        {
            if (Volatile.Read(ref _closed) != 0)
                return LibraryReasons.Text(LibraryStatus.StaleGeneration);
            var sourceStatus = _source.Status;
            if (sourceStatus == LibraryStatus.StaleGeneration)
                return _source.Reason;
            return HookState switch
            {
                HookRegistrationState.Removed => LibraryReasons.Text(LibraryStatus.StaleGeneration),
                HookRegistrationState.Refused => HookReason ?? LibraryReasons.Text(LibraryStatus.Unavailable),
                HookRegistrationState.Pending => sourceStatus == LibraryStatus.Pending
                    ? _source.Reason
                    : LibraryReasons.Text(LibraryStatus.Pending),
                _ => _source.Reason,
            };
        }
    }

    /// <summary>Dispatches an owner-initiated call through the shared <see cref="LibraryGameSource{TRequest, TReply}"/> chain.
    /// Rejects calls from other mods or after disposal/refusal.</summary>
    public LibraryResult<TReply> Dispatch(LibraryWorld world, TRequest request)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _ready) == 0)
            return new(LibraryStatus.StaleGeneration);
        var hookState = HookState;
        if (hookState == HookRegistrationState.Removed)
            return new(LibraryStatus.StaleGeneration);
        if (hookState == HookRegistrationState.Refused)
            return new(LibraryStatus.Unavailable);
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
        adapter._hook?.SetStateChanged(adapter.NotifyStateChanged);
        try
        {
            adapter._source = libraries.DefineGameAdapter(key, adapter.InvokeOriginal);
        }
        catch
        {
            adapter.Close();
            throw;
        }

        mod.UnloadStarting += adapter._onUnloadStarting;
        mod.Retiring += adapter._onRetire;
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
        _mod.UnloadStarting -= _onUnloadStarting;
        _mod.Retiring -= _onRetire;
        var hook = Interlocked.Exchange(ref _hook, null);
        hook?.SetStateChanged(null);
        hook?.Remove();
        var observer = Interlocked.Exchange(ref _stateObserver, null);
        try { observer?.Invoke(); }
        catch { /* observer must not disrupt adapter teardown */ }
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

        var scopeIdx = LibraryGameThreadState.PushSigScope(this, call.CaptureScope());
        LibraryStatus entryStatus;
        LibraryResult<TReply> result;
        bool hasSavedReturn;
        ulong savedReturnRaw;
        try
        {
            entryStatus = LibraryGameAdapter.DispatchOwned(_mod, Role, _source, request, out result);
        }
        finally
        {
            LibraryGameThreadState.PopSigScope(scopeIdx, out hasSavedReturn, out savedReturnRaw);
        }

        if (entryStatus == LibraryStatus.Success && result.Succeeded && _codec.IsValidReply(result.Value))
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
                if (hasSavedReturn)
                    _codec.WriteRawReturn(call, savedReturnRaw);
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
            if (hasSavedReturn)
                _codec.WriteRawReturn(call, savedReturnRaw);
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
        var scopeIdx = LibraryGameThreadState.FindActiveSigScope(this);
        if (scopeIdx >= 0)
        {
            if (LibraryGameThreadState.IsSigOriginalConsumed(scopeIdx))
                return LibraryAnswer<TReply>.Reject();

            var activeCall = LibraryGameThreadState.GetSigCallScope(scopeIdx).Bind();
            if (activeCall.OriginalCalled)
            {
                LibraryGameThreadState.MarkSigOriginalConsumed(scopeIdx, invoked: true);
                return LibraryAnswer<TReply>.Reject();
            }

            if (!_codec.WriteRequest(activeCall, request))
                return LibraryAnswer<TReply>.Reject();

            LibraryGameThreadState.MarkSigOriginalConsumed(scopeIdx);
            activeCall.CallOriginal();
            var invoked = activeCall.OriginalCalled;
            LibraryGameThreadState.RecordSigOriginalInvoked(scopeIdx, invoked);
            if (!invoked)
                return LibraryAnswer<TReply>.Reject();

            var raw = _codec.ReadRawReturn(activeCall);
            LibraryGameThreadState.RecordSigSavedReturn(scopeIdx, raw);
            return _codec.DecodeReturn(raw, out var reply)
                ? LibraryAnswer<TReply>.Accept(reply)
                : LibraryAnswer<TReply>.Reject();
        }

        // Direct call path (consumer TryCall or owner Dispatch without an active native SigCall).
        if (Volatile.Read(ref _closed) != 0 || !_mod.Alive || _mod.Unloading)
            return LibraryAnswer<TReply>.Reject();
        if (HookState is not (HookRegistrationState.Installed or HookRegistrationState.Pending) || _sig.Invoke == SigInvoke.None)
            return LibraryAnswer<TReply>.Reject();

        var frame = default(SigFrame);
        if (!_codec.WriteFrame(ref frame, request))
            return LibraryAnswer<TReply>.Reject();

        var passthroughIdx = LibraryGameThreadState.PushPassthrough(this);
        try
        {
            TypedHooks.Invoke(_sig, ref frame);
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException)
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
            LibraryGameThreadState.PopPassthrough(passthroughIdx);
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
public sealed class LibraryGameBridge<TRequest, TReply> : IDisposable, ILibraryGameAdapterNotifier
{
    private const int InitialScopeCapacity = 8;

    private struct BridgeScopeSlot
    {
        public LibraryGameBridge<TRequest, TReply>? Owner;
        public Func<TRequest, LibraryAnswer<TReply>>? InvokeOriginal;
        public bool OriginalConsumed;
        public bool OriginalInvoked;
        public LibraryAnswer<TReply> OriginalAnswer;
    }

    private sealed record VerifiedCallback(MethodInfo Method, Type? TargetType);

    [ThreadStatic] private static BridgeScopeSlot[]? t_bridgeScopes;
    [ThreadStatic] private static int t_bridgeScopeCount;

    private readonly ModContext _mod;
    private readonly Assembly? _ownerAssembly;
    private readonly Func<TRequest, bool> _validRequest;
    private readonly Func<TReply, bool> _validReply;
    private readonly Func<string?> _onUnloadStarting;
    private readonly Action _onRetire;
    private Func<TRequest, LibraryAnswer<TReply>>? _directOriginal;
    private VerifiedCallback? _lastVerified;
    private LibraryGameSource<TRequest, TReply> _source;
    private Action? _stateObserver;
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
        _onUnloadStarting = OnUnloadStarting;
        _onRetire = Close;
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

        if (!ReferenceEquals(ModContext.CurrentMod, _mod))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.UnauthorizedOrigin);

        if (ModAttribution.FlowedMod is { } flowed && !ReferenceEquals(flowed, _mod))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.UnauthorizedOrigin);

        if (!IsOwnedCallbackFast(invokeOriginal))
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

        if (!LibraryGameAdapter.IsEligibleThread(Role))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.WrongThread);

        if (!_validRequest(request))
            return LibraryGameOutcome<TReply>.IgnoredResult(LibraryStatus.InvalidRequest);

        var scopeIdx = PushBridgeScope(invokeOriginal);
        LibraryStatus entryStatus;
        LibraryResult<TReply> result;
        bool originalInvoked;
        LibraryAnswer<TReply> originalAnswer;
        try
        {
            entryStatus = LibraryGameAdapter.DispatchOwned(_mod, Role, _source, request, out result);
        }
        finally
        {
            PopBridgeScope(scopeIdx, out originalInvoked, out originalAnswer);
        }

        if (entryStatus != LibraryStatus.Success)
            return LibraryGameOutcome<TReply>.IgnoredResult(entryStatus, originalInvoked, originalAnswer);
        return LibraryGameOutcome<TReply>.FromDispatch(result, originalInvoked, originalAnswer);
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
        mod.UnloadStarting += bridge._onUnloadStarting;
        mod.Retiring += bridge._onRetire;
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
        _mod.UnloadStarting -= _onUnloadStarting;
        _mod.Retiring -= _onRetire;
        Volatile.Write(ref _directOriginal, null);
        Volatile.Write(ref _lastVerified, null);
        var observer = Interlocked.Exchange(ref _stateObserver, null);
        try { observer?.Invoke(); }
        catch { /* observer must not disrupt bridge teardown */ }
    }

    LibraryStatus ILibraryGameAdapterState.RegistrationStatus => Volatile.Read(ref _closed) != 0
        ? LibraryStatus.StaleGeneration : LibraryStatus.Success;
    void ILibraryGameAdapterNotifier.SetStateObserver(Action? observer) => Volatile.Write(ref _stateObserver, observer);

    private bool IsOwnedCallbackFast(Func<TRequest, LibraryAnswer<TReply>> callback)
    {
        if (!callback.HasSingleTarget || callback.Target is Delegate)
            return false;
        var method = callback.Method;
        var targetType = callback.Target?.GetType();
        if (Volatile.Read(ref _lastVerified) is { } cached &&
            ReferenceEquals(method, cached.Method) &&
            ReferenceEquals(targetType, cached.TargetType))
            return true;
        if (!LibraryGameAdapter.IsOwnedCallback(callback, _mod, _ownerAssembly, out _))
            return false;
        if (Volatile.Read(ref _closed) == 0)
            Volatile.Write(ref _lastVerified, new VerifiedCallback(method, targetType));
        return true;
    }

    private int PushBridgeScope(Func<TRequest, LibraryAnswer<TReply>> invokeOriginal)
    {
        var idx = t_bridgeScopeCount;
        var slots = t_bridgeScopes;
        if (slots is null || idx >= slots.Length)
        {
            Array.Resize(ref slots, slots is null ? InitialScopeCapacity : slots.Length * 2);
            t_bridgeScopes = slots;
        }
        slots[idx] = new BridgeScopeSlot { Owner = this, InvokeOriginal = invokeOriginal };
        t_bridgeScopeCount = idx + 1;
        return idx;
    }

    private static void PopBridgeScope(int idx, out bool originalInvoked, out LibraryAnswer<TReply> originalAnswer)
    {
        var slots = t_bridgeScopes;
        if (slots is not null && (uint)idx < (uint)slots.Length)
        {
            originalInvoked = slots[idx].OriginalInvoked;
            originalAnswer = slots[idx].OriginalAnswer;
            slots[idx] = default;
        }
        else
        {
            originalInvoked = false;
            originalAnswer = default;
        }
        t_bridgeScopeCount = idx;
    }

    private int FindActiveScopeIndex()
    {
        var slots = t_bridgeScopes;
        if (slots is null) return -1;
        for (var i = t_bridgeScopeCount - 1; i >= 0; i--)
        {
            if (ReferenceEquals(slots[i].Owner, this) && slots[i].InvokeOriginal is not null)
                return i;
        }
        return -1;
    }

    private LibraryAnswer<TReply> InvokeOriginal(TRequest request)
    {
        var scopeIdx = FindActiveScopeIndex();
        if (scopeIdx >= 0)
        {
            var slots = t_bridgeScopes!;
            if (slots[scopeIdx].OriginalConsumed || !_validRequest(request))
                return LibraryAnswer<TReply>.Reject();

            var callback = slots[scopeIdx].InvokeOriginal!;
            slots[scopeIdx].OriginalConsumed = true;
            slots[scopeIdx].OriginalInvoked = true;
            var answer = callback(request);
            if (answer.TryGetValue(out var val) && !_validReply(val))
                return LibraryAnswer<TReply>.Reject();
            t_bridgeScopes![scopeIdx].OriginalAnswer = answer;
            return answer;
        }

        if (Volatile.Read(ref _closed) != 0 || !_mod.Alive || _mod.Unloading || !_validRequest(request))
            return LibraryAnswer<TReply>.Reject();

        var direct = Volatile.Read(ref _directOriginal);
        if (direct is null)
            return LibraryAnswer<TReply>.Reject();

        var passthroughIdx = LibraryGameThreadState.PushPassthrough(this);
        try
        {
            var answer = direct(request);
            if (answer.TryGetValue(out var val) && !_validReply(val))
                return LibraryAnswer<TReply>.Reject();
            return answer;
        }
        finally
        {
            LibraryGameThreadState.PopPassthrough(passthroughIdx);
        }
    }
}
