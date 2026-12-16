// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Key for a library-owned game function that other mods can bind, call or hook through Kiln's
/// community libraries registry. It contains no address, pointer or runtime permission.</summary>
/// <typeparam name="TRequest">Portable request shape validated on entry and after any before-hook edit.</typeparam>
/// <typeparam name="TReply">Portable reply shape validated after cancellation, override or original execution.</typeparam>
/// <param name="Id">Provider-qualified member name from the contract.</param>
/// <param name="Contract">Canonical JSON for the input and output shapes, role, effect and allowed modes.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryGameFunction<TRequest, TReply>(string Id, string Contract);

internal enum LibraryGameVerdict : byte
{
    Pass = 0,
    Edit = 1,
    Cancel = 2,
}

/// <summary>Verdict returned by a before-hook on a <see cref="LibraryGameFunction{TRequest, TReply}"/>.
/// Use <see cref="Pass"/> to leave the request unchanged, <see cref="Edit"/> to propose a validated replacement
/// request when the contract allows <c>edit</c>, or <see cref="Cancel"/> to short-circuit execution with a
/// validated reply when the contract allows <c>cancel</c>.</summary>
/// <typeparam name="TRequest">Portable request shape of the target game function.</typeparam>
/// <typeparam name="TReply">Portable reply shape of the target game function.</typeparam>
[Experimental("KILNX036")]
public readonly struct LibraryGameChange<TRequest, TReply>
{
    private LibraryGameChange(LibraryGameVerdict verdict, TRequest request, TReply reply)
    {
        Verdict = verdict;
        Request = request;
        Reply = reply;
    }

    internal LibraryGameVerdict Verdict { get; }
    internal TRequest Request { get; }
    internal TReply Reply { get; }

    /// <summary>Keep the current request unchanged and continue to the next before-hook.</summary>
    public static LibraryGameChange<TRequest, TReply> Pass() => new(LibraryGameVerdict.Pass, default!, default!);

    /// <summary>Propose a replacement request for later hooks and the target function.
    /// Requires the function's contract to declare <c>edit</c>; Kiln validates the value before applying it.</summary>
    /// <param name="request">Replacement request value to validate against the input contract.</param>
    public static LibraryGameChange<TRequest, TReply> Edit(TRequest request) =>
        new(LibraryGameVerdict.Edit, request, default!);

    /// <summary>Stop the before-chain and skip the override, original and after phases with a validated reply.
    /// Requires the function's contract to declare <c>cancel</c>; read-only <c>observe</c> hooks still run.</summary>
    /// <param name="reply">Reply value to validate against the output contract and return to the caller.</param>
    public static LibraryGameChange<TRequest, TReply> Cancel(TReply reply) =>
        new(LibraryGameVerdict.Cancel, default!, reply);
}

// Per-invocation broker callback backing LibraryOriginal<TRequest, TReply>. The host keeps a strong reference
// only for the duration of the winning override and closes it on exit so escaped handles retain nothing.
internal interface ILibraryOriginal<TRequest, TReply>
{
    LibraryAnswer<TReply> Invoke(TRequest request);
}

/// <summary>Single-use handle passed to the winning override of a <see cref="LibraryGameFunction{TRequest, TReply}"/>.
/// Call <see cref="Invoke"/> at most once on the active dispatch thread during that override to run the provider's
/// original implementation under provider context with contract validation.</summary>
/// <typeparam name="TRequest">Portable request shape of the target game function.</typeparam>
/// <typeparam name="TReply">Portable reply shape of the target game function.</typeparam>
[Experimental("KILNX036")]
public readonly struct LibraryOriginal<TRequest, TReply>
{
    private readonly WeakReference<ILibraryOriginal<TRequest, TReply>>? _call;

    internal LibraryOriginal(ILibraryOriginal<TRequest, TReply> call) =>
        _call = new(call ?? throw new ArgumentNullException(nameof(call)));

    /// <summary>Run the provider's original implementation once on this thread during the winning override.
    /// Kiln validates <paramref name="request"/> and the provider's reply against the contract under provider
    /// context. A repeated, cross-thread, expired or rejected call returns an unaccepted default answer without
    /// invoking the original again.</summary>
    /// <param name="request">Request value passed to the provider's original implementation.</param>
    /// <returns>The provider's validated <see cref="LibraryAnswer{T}"/>, or default when unavailable or refused.</returns>
    public LibraryAnswer<TReply> Invoke(TRequest request) =>
        _call is not null && _call.TryGetTarget(out var call) ? call.Invoke(request) : default;
}

/// <summary>Provider-owned handle for dispatching a <see cref="LibraryGameFunction{TRequest, TReply}"/> through
/// Kiln's hook chain. Keep this handle with its declaring provider; other mods cannot dispatch through it.
/// Providers may dispatch hook-only functions even when consumers cannot call them directly.</summary>
/// <typeparam name="TRequest">Portable request shape of the declared game function.</typeparam>
/// <typeparam name="TReply">Portable reply shape of the declared game function.</typeparam>
[Experimental("KILNX036")]
public readonly struct LibraryGameSource<TRequest, TReply>
{
    private readonly LibraryToken<TRequest, TReply> _token;

    internal LibraryGameSource(LibraryToken<TRequest, TReply> token) => _token = token;

    /// <summary>Current availability of this provider's source handle. Each dispatch checks the world separately.</summary>
    public LibraryStatus Status => _token.Status;

    /// <summary>Human-readable explanation of the current source handle status.</summary>
    public string Reason => _token.Reason;

    /// <summary>Dispatch an owner-initiated or game-initiated entry through the shared before, override, original,
    /// after and observe chain on the declared tick. Pass the provider's current <c>Context.Libraries.World</c>.</summary>
    /// <param name="world">Current world token captured by the owning provider.</param>
    /// <param name="request">Request value validated against the declared input contract before hooks run.</param>
    /// <returns>The final validated reply or a bounded failure result.</returns>
    public LibraryResult<TReply> Dispatch(LibraryWorld world, TRequest request) => _token.Run(world, request, default!);
}

/// <summary>Helpers for inspecting a <see cref="LibraryAnswer{T}"/> returned by
/// <see cref="LibraryOriginal{TRequest, TReply}.Invoke"/> inside an override handler.</summary>
[Experimental("KILNX036")]
public static class LibraryAnswerExtensions
{
    /// <summary>True when <paramref name="answer"/> carries an accepted reply value.</summary>
    /// <typeparam name="T">Reply value type.</typeparam>
    /// <param name="answer">Answer to inspect.</param>
    public static bool IsAccepted<T>(this LibraryAnswer<T> answer) => answer.Status == LibraryStatus.Success;

    /// <summary>True when <paramref name="answer"/> is a deliberate domain refusal created with
    /// <see cref="LibraryAnswer{T}.Reject"/>.</summary>
    /// <typeparam name="T">Reply value type.</typeparam>
    /// <param name="answer">Answer to inspect.</param>
    public static bool IsRejected<T>(this LibraryAnswer<T> answer) => answer.Status == LibraryStatus.Rejected;

    /// <summary>Read the accepted reply value if <paramref name="answer"/> succeeded.</summary>
    /// <typeparam name="T">Reply value type.</typeparam>
    /// <param name="answer">Answer to inspect.</param>
    /// <param name="value">Receives the accepted value when this method returns <see langword="true"/>; otherwise default.</param>
    /// <returns><see langword="true"/> when <paramref name="answer"/> was accepted; otherwise <see langword="false"/>.</returns>
    public static bool TryGetValue<T>(this LibraryAnswer<T> answer, [MaybeNullWhen(false)] out T value)
    {
        if (answer.Status == LibraryStatus.Success)
        {
            value = answer.Value;
            return true;
        }
        value = default;
        return false;
    }
}

internal delegate void LibraryGameAfter<in TRequest, in TReply>(TRequest request, TReply reply);
internal delegate void LibraryGameObserve<in TRequest, in TReply>(TRequest request, TReply reply);

// Optional secondary internal bridge for trusted Kiln.Hooks game-function adapters (keeps ILibraryClient unchanged).
internal interface ILibraryOwnedCallback
{
    void Invoke(LibraryWorld world);
}

// Only host-owned adapters implement this. The broker reads it under its own lock, so implementations
// must read the local registration flags without calling into the source, the game or user code.
internal interface ILibraryGameAdapterState
{
    LibraryStatus RegistrationStatus { get; }
}

internal interface ILibraryGameCallbackClient
{
    LibraryStatus RunGameCallback<TCallback>(LibraryRole role, ref TCallback callback)
        where TCallback : struct, ILibraryOwnedCallback;
    LibraryToken<T, R> DeclareGameAdapter<T, R>(LibraryDescriptor key, Delegate implementation);
}

internal static class LibraryGameHooks
{
    internal const string Kind = "gameFunction";

    // Rebind single-target Action<TRequest, TReply> callbacks to phase-specific delegates without
    // introducing a Kiln.Api wrapper lambda, preserving Method and Target assembly identity for owner checks.
    internal static Delegate Rebind<TDelegate>(Delegate handler) where TDelegate : Delegate
    {
        if (handler.GetInvocationList().Length != 1) return handler;
        var rebound = handler.Target is null
            ? Delegate.CreateDelegate(typeof(TDelegate), handler.Method, throwOnBindFailure: false)
                ?? Delegate.CreateDelegate(typeof(TDelegate), null, handler.Method, throwOnBindFailure: false)
            : Delegate.CreateDelegate(typeof(TDelegate), handler.Target, handler.Method, throwOnBindFailure: false);
        return rebound ?? handler;
    }
}
