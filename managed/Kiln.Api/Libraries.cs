// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

[assembly: System.Reflection.AssemblyMetadata("Kiln.Library.Runtime.v1", "csharp/1/1/0.2.63")]

namespace Kiln;

/// <summary>A generated description of a provider call. Bind it through the consumer's mod context.</summary>
/// <param name="Id">Provider-qualified member name from the contract.</param>
/// <param name="Contract">Canonical JSON for the exact input and output shapes and call policy.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryCall<TRequest, TReply>(string Id, string Contract);

/// <summary>Key for an ordered vote about one subject. The provider declares the default and fault decisions.</summary>
/// <param name="Id">Provider-qualified decision name.</param>
/// <param name="Contract">Canonical JSON for the subject and decision policy.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryDecision<T>(string Id, string Contract);

/// <summary>Key for a rule that passes a value through a chain of ordered modifiers.</summary>
/// <param name="Id">Provider-qualified modifier name.</param>
/// <param name="Contract">Canonical JSON for the subject, value and composition policy.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryModifier<T, TValue>(string Id, string Contract);

/// <summary>Key for a fact published by its declared provider to subscribed consumers.</summary>
/// <param name="Id">Provider-qualified notice name.</param>
/// <param name="Contract">Canonical JSON for the notice payload and delivery policy.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryNotice<T>(string Id, string Contract);

/// <summary>Key for a copied value from a supported game operation. It contains no address or permission.</summary>
/// <param name="Id">Provider-qualified observation name.</param>
/// <param name="Contract">Canonical JSON for the copied value and allowed observation phase.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryObservation<T>(string Id, string Contract);

/// <summary>Lifecycle of a listener registration, including pending installation and retirement.</summary>
[Experimental("KILNX036")]
public enum LibrarySubscriptionState
{
    /// <summary>Registration was refused or the required operation is unavailable.</summary>
    Unavailable,
    /// <summary>Kiln accepted the listener and owns its lifetime. Wait for delivery to become ready.</summary>
    AcceptedPending,
    /// <summary>The listener is eligible for delivery while all required proofs remain current.</summary>
    Ready,
    /// <summary>New delivery has stopped and an earlier callback or native reference is draining.</summary>
    Closing,
    /// <summary>Kiln stopped the listener after a fault or invalid reply.</summary>
    Disabled,
    /// <summary>The registration belongs to a retired generation or has been disposed.</summary>
    Stale
}

/// <summary>A snapshot of this registration. Revision changes when readiness changes. It is not an invocation grant.</summary>
/// <param name="State">Lifecycle state when the snapshot was taken.</param>
/// <param name="Revision">Change marker local to this registration.</param>
/// <param name="Status">Result code for operations depending on this listener.</param>
/// <param name="Reason">Human-readable explanation of the current state.</param>
[Experimental("KILNX036")]
public readonly record struct LibraryReadiness(LibrarySubscriptionState State, long Revision, LibraryStatus Status, string Reason)
{
    internal static LibraryReadiness From(LibraryStatus status, string? reason = null)
    {
        var (state, revision) = status switch
        {
            LibraryStatus.Pending => (LibrarySubscriptionState.AcceptedPending, 1L),
            LibraryStatus.Success => (LibrarySubscriptionState.Ready, 2L),
            LibraryStatus.InvalidResponse or LibraryStatus.ProviderFault => (LibrarySubscriptionState.Disabled, 3L),
            LibraryStatus.StaleGeneration => (LibrarySubscriptionState.Stale, long.MaxValue),
            _ => (LibrarySubscriptionState.Unavailable, 2L),
        };
        return new(state, revision, status, reason ?? Describe(status));
    }

    internal static string Describe(LibraryStatus status) => status switch
    {
        LibraryStatus.ProviderFault => "This listener threw an exception and was disabled.",
        LibraryStatus.InvalidResponse => "This listener returned an invalid answer and was disabled.",
        _ => LibraryReasons.Text(status),
    };
}

/// <summary>Which local world may execute the operation.</summary>
[Experimental("KILNX036")]
public enum LibraryRole
{
    /// <summary>No eligible world role is available.</summary>
    None,
    /// <summary>The server world of a dedicated server or a hosting player.</summary>
    Authority,
    /// <summary>A local client world running a client-side integration.</summary>
    Client
}

/// <summary>Response of one decision listener. The first decisive vote ends the chain.</summary>
[Experimental("KILNX036")]
public enum LibraryVote
{
    /// <summary>Defer to the next listener or the declared default.</summary>
    Pass,
    /// <summary>Return a positive decision. The owner must still enforce required policies.</summary>
    Allow,
    /// <summary>Return a negative decision and skip later voters.</summary>
    Deny
}

/// <summary>Pass preserves the current value. Refuse ends the chain without producing a value.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryChange<T>
{
    private LibraryChange(PointVerdict verdict, T value) { Verdict = verdict; Value = value; }
    internal PointVerdict Verdict { get; }
    internal T Value { get; }
    /// <summary>Keep the current value and continue to the next modifier.</summary>
    public static LibraryChange<T> Pass() => new(PointVerdict.Pass, default!);
    /// <summary>Propose a new current value. Kiln validates it before the next modifier sees it.</summary>
    public static LibraryChange<T> Replace(T value) => new(PointVerdict.Set, value);
    /// <summary>Stop the chain and return <see cref="LibraryStatus.Rejected"/> to its provider.</summary>
    public static LibraryChange<T> Refuse() => new(PointVerdict.Refuse, default!);
}

/// <summary>A world token belongs to one owner and one live role. Ask for a fresh one at the start of each action.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryWorld : IEquatable<LibraryWorld>
{
    internal LibraryWorld(LibraryStatus status, object? stamp = null, long epoch = 0, LibraryRole role = LibraryRole.None)
    {
        Status = status;
        Stamp = stamp;
        Epoch = epoch;
        Role = role;
    }
    internal object? Stamp { get; }
    internal long Epoch { get; }
    /// <summary>The world role for which the token was issued.</summary>
    public LibraryRole Role { get; }
    /// <summary>Result of capturing the token. Kiln checks current validity again at use.</summary>
    public LibraryStatus Status { get; }

    /// <summary>Compares the issuing owner, epoch, role and status. Equal tokens can both be expired.</summary>
    public bool Equals(LibraryWorld other) => ReferenceEquals(Stamp, other.Stamp) && Epoch == other.Epoch &&
        Role == other.Role && Status == other.Status;
    /// <summary>Whether the object is a token for the same issuer, epoch, role and status.</summary>
    public override bool Equals(object? obj) => obj is LibraryWorld other && Equals(other);
    /// <summary>Process-local hash of this token. Never persist it as a world identifier.</summary>
    public override int GetHashCode() => HashCode.Combine(
        Stamp is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Stamp), Epoch, Role, Status);
    /// <summary>Compare token identity without checking whether either token is still usable.</summary>
    public static bool operator ==(LibraryWorld left, LibraryWorld right) => left.Equals(right);
    /// <summary>Whether the tokens differ in issuer, epoch, role or capture status.</summary>
    public static bool operator !=(LibraryWorld left, LibraryWorld right) => !left.Equals(right);
}

/// <summary>A call bound to this consumer and this provider generation. No automatic retries or rebinding.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryBinding<TRequest, TReply>
{
    private readonly LibraryToken<TRequest, TReply> _token;
    internal LibraryBinding(LibraryToken<TRequest, TReply> token) => _token = token;
    /// <summary>Current availability of this consumer's binding. The next call checks the world separately.</summary>
    public LibraryStatus Status => _token.Status;
    /// <summary>Human-readable explanation of the current binding status.</summary>
    public string Reason => _token.Reason;
    /// <summary>Ask the bound provider once on the declared tick. Pass the current <c>Context.Libraries.World</c>.
    /// Check <c>Succeeded</c> before reading <c>Value</c>. On failure inspect <c>Reason</c> and <c>Remedy</c>.</summary>
    public LibraryResult<TReply> TryCall(LibraryWorld world, TRequest request) => _token.Run(world, request, default!);
    internal LibraryResult<TReply> QueryProduct(LibraryWorld world, TRequest request, ILibraryProduct product) =>
        _token.Run(world, request, default!, product);
}

/// <summary>Provider handle for asking the registered voters about a subject.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryDecisionSource<T>
{
    private readonly LibraryToken<T, bool> _token;
    internal LibraryDecisionSource(LibraryToken<T, bool> token) => _token = token;
    /// <summary>Ask voters. The owner still enforces mandatory policy before taking action.</summary>
    public LibraryResult<bool> Decide(LibraryWorld world, T subject) => _token.Run(world, subject, false);
}

/// <summary>Provider handle for applying an ordered chain of changes to a value.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryModifierSource<T, TValue>
{
    private readonly LibraryToken<T, TValue> _token;
    internal LibraryModifierSource(LibraryToken<T, TValue> token) => _token = token;
    /// <summary>Start with <paramref name="initial"/> and return the final accepted value or the reason the chain stopped.</summary>
    public LibraryResult<TValue> Apply(LibraryWorld world, T subject, TValue initial) => _token.Run(world, subject, initial);
}

/// <summary>Provider handle for publishing facts to the listeners for one notice.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryNoticeSource<T>
{
    private readonly LibraryToken<T, bool> _token;
    internal LibraryNoticeSource(LibraryToken<T, bool> token) => _token = token;
    /// <summary>Deliver the fact synchronously in resolved order. A faulting listener is isolated from the others.</summary>
    public LibraryStatus Publish(LibraryWorld world, T fact) => _token.Run(world, fact, true).Status;
}

/// <summary>An owner-bound contribution. Dispose removes this registration even during a callback.</summary>
[Experimental("KILNX036")]
public sealed class LibrarySubscription : IDisposable
{
    private readonly WeakReference<ILibraryRegistration>? _registration;
    private readonly LibraryStatus _status;
    private readonly string? _reason;
    internal LibrarySubscription(ILibraryRegistration registration) => _registration = new(registration);
    internal LibrarySubscription(LibraryStatus status, string? reason = null) { _status = status; _reason = reason; }
    internal ILibraryRegistration? Registration => _registration is not null && _registration.TryGetTarget(out var row) ? row : null;
    /// <summary>AcceptedPending transfers ownership. Only Ready permits dependent operations.</summary>
    public LibraryReadiness Readiness => Registration?.Readiness ??
        LibraryReadiness.From(_registration is null ? _status : LibraryStatus.StaleGeneration, _reason);
    /// <summary>Current registration status or the original reason a request was refused.</summary>
    public LibraryStatus Status => _registration is null ? _status :
        _registration.TryGetTarget(out var row) ? row.Status : LibraryStatus.StaleGeneration;
    /// <summary>Human-readable explanation of the registration status.</summary>
    public string Reason => _reason ?? LibraryReadiness.Describe(Status);
    /// <summary>Stop future delivery. An admitted callback can finish. Repeated disposal is safe.</summary>
    public void Dispose()
    {
        if (_registration is not null && _registration.TryGetTarget(out var row)) row.Dispose();
    }
}

/// <summary>Publish or use another mod's C# API in this process. Declare providers and bind imports in
/// <see cref="Mod.OnLoad"/>. Use the current world on the member's declared tick.</summary>
/// <remarks>
/// <para>Off by default. Set <c>mods.community_libraries</c> to <c>true</c> in <c>kiln/kiln.json</c> and
/// restart. Enable both packages in the same profile. Declare the provider in <c>dependencies</c> and each
/// imported member in <c>libraries.uses</c>. A missing optional integration returns an unavailable handle.</para>
/// <para>Use a call for a synchronous reply, a decision for a vote, a modifier to adjust a value and a notice
/// to publish a fact. A library does not automatically install packages or send calls across the network.</para>
/// <para>See the <see href="https://frostdev.io/kiln/wiki/community-libraries">setup walkthrough</see> and
/// <see href="https://frostdev.io/kiln/api/modding/community-libraries.html#import-only-what-you-use">C# consumer example</see>.</para>
/// </remarks>
[Experimental("KILNX036")]
public sealed class ModLibraries
{
    internal static readonly ModLibraries None = new(null);
    private readonly WeakReference<ILibraryClient>? _client;
    internal ModLibraries(ILibraryClient? client) => _client = client is null ? null : new(client);
    private ILibraryClient? Client => _client is not null && _client.TryGetTarget(out var client) ? client : null;
    private ILibraryClient Setup => Client ?? throw new InvalidOperationException("No authorized library setup is active.");

    // Selection may run code on the event itself before a listener is admitted.
    internal bool MayReceiveEvent => _client is null || Client?.MayReceiveEvent == true;

    // Ordinary events must keep an author alive for the handler, but do not
    // create a library call frame. A missing target of a weak reference is
    // retired, distinct from a legacy mod that never opted in.
    internal readonly struct EventAdmission : IDisposable
    {
        private readonly ILibraryClient? _owner;
        internal bool Refused { get; }

        internal EventAdmission(ModLibraries? libraries)
        {
            if (libraries?._client is null) return;
            if (libraries.Client is { } owner && owner.TryEnterEvent()) _owner = owner;
            else Refused = true;
        }

        public void Dispose() => _owner?.LeaveEvent();
    }

    /// <summary>Capture a token for this owner and current role. Get a fresh token at the start of each action.</summary>
    public LibraryWorld World => Client?.Capture() ?? default;
    /// <summary>Initial owner of the current action, if any.</summary>
    public string? Origin => Client?.Origin;
    /// <summary>Immediate invoker of this handler, if any.</summary>
    public string? Caller => Client?.Caller;

    /// <summary>Register the implementation of a declared call during setup. Return a deliberate refusal for an unsupported request.</summary>
    public void Provide<TRequest, TReply>(LibraryCall<TRequest, TReply> key, Func<TRequest, LibraryAnswer<TReply>> handler) =>
        Setup.Declare<TRequest, TReply>(new(key.Id, key.Contract, "call"), handler ?? throw new ArgumentNullException(nameof(handler)));
    /// <summary>Provide an authority query using the applied integer declared for this member.
    /// Kiln checks its schema and required edits before delivery and again before returning the answer.</summary>
    public void ProvideFromNumber<TRequest, TReply>(LibraryCall<TRequest, TReply> key, Func<TRequest, int, LibraryAnswer<TReply>> handler) =>
        Setup.Declare<TRequest, TReply>(new(key.Id, key.Contract, "call"), handler ?? throw new ArgumentNullException(nameof(handler)));
    /// <summary>Register a query whose availability follows the exact observation declared in the package.</summary>
    public void Provide<TRequest, TReply>(LibraryCall<TRequest, TReply> key, Func<TRequest, LibraryAnswer<TReply>> handler, LibrarySubscription source) =>
        Setup.Declare<TRequest, TReply>(new(key.Id, key.Contract, "call"), handler ?? throw new ArgumentNullException(nameof(handler)),
            source?.Registration ?? throw new InvalidOperationException("The required observation was not accepted."));
    /// <summary>Bind a declared import to its resolved provider generation. Check the returned status for optional integrations.</summary>
    public LibraryBinding<TRequest, TReply> Bind<TRequest, TReply>(LibraryCall<TRequest, TReply> key) =>
        new(Client?.Bind<TRequest, TReply>(new(key.Id, key.Contract, "call")) ?? default);
    /// <summary>Bind a declared <c>gameFunction</c> import to its resolved provider generation for direct calls.
    /// Requires the function's contract to allow <c>call</c>; check the returned status for optional or unavailable integrations.</summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="key">Generated contract key for the imported <c>gameFunction</c> member.</param>
    public LibraryBinding<TRequest, TReply> Bind<TRequest, TReply>(LibraryGameFunction<TRequest, TReply> key) =>
        new(Client?.Bind<TRequest, TReply>(new(key.Id, key.Contract, LibraryGameHooks.Kind)) ?? default);

    /// <summary>Define a decision owned by this provider during setup.</summary>
    public LibraryDecisionSource<T> Define<T>(LibraryDecision<T> key) =>
        new(Setup.Declare<T, bool>(new(key.Id, key.Contract, "decision"), null));
    /// <summary>Define a modifier chain owned by this provider during setup.</summary>
    public LibraryModifierSource<T, TValue> Define<T, TValue>(LibraryModifier<T, TValue> key) =>
        new(Setup.Declare<T, TValue>(new(key.Id, key.Contract, "modifier"), null));
    /// <summary>Define a notice during setup and keep the publishing handle with its provider.</summary>
    public LibraryNoticeSource<T> Define<T>(LibraryNotice<T> key) =>
        new(Setup.Declare<T, bool>(new(key.Id, key.Contract, "notice"), null));
    /// <summary>Define a library-owned game function during setup and register its original implementation.
    /// Keep the returned source handle with this provider to dispatch owner-initiated or game-initiated calls
    /// through Kiln's shared hook chain.</summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="key">Generated contract key for the declared <c>gameFunction</c> member.</param>
    /// <param name="original">Provider-owned original implementation invoked unless cancelled or replaced by an override.</param>
    /// <returns>An owner-bound handle for dispatching through the shared hook chain.</returns>
    public LibraryGameSource<TRequest, TReply> Define<TRequest, TReply>(
        LibraryGameFunction<TRequest, TReply> key,
        Func<TRequest, LibraryAnswer<TReply>> original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return new(Setup.Declare<TRequest, TReply>(new(key.Id, key.Contract, LibraryGameHooks.Kind), original));
    }
    internal LibraryGameSource<TRequest, TReply> DefineGameAdapter<TRequest, TReply>(
        LibraryGameFunction<TRequest, TReply> key,
        Func<TRequest, LibraryAnswer<TReply>> original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (Setup is not ILibraryGameCallbackClient host)
            throw new InvalidOperationException("No authorized library game adapter setup is active.");
        return new(host.DeclareGameAdapter<TRequest, TReply>(new(key.Id, key.Contract, LibraryGameHooks.Kind), original));
    }
    internal LibraryStatus RunGameCallback<TCallback>(LibraryRole role, ref TCallback callback)
        where TCallback : struct, ILibraryOwnedCallback
    {
        if (Client is not ILibraryGameCallbackClient host) return LibraryStatus.Unavailable;
        return host.RunGameCallback(role, ref callback);
    }

    /// <summary>Register an ordered voter during setup. Pass to let the next voter decide.</summary>
    public LibrarySubscription Subscribe<T>(LibraryDecision<T> key, Func<T, LibraryVote> vote, PointOrder? order = null) =>
        Subscribe<T, bool>(new LibraryDescriptor(key.Id, key.Contract, "decision"), vote, order);
    /// <summary>The callback receives the immutable subject, original value and current value, in that order.</summary>
    public LibrarySubscription Subscribe<T, TValue>(LibraryModifier<T, TValue> key, Func<T, TValue, TValue, LibraryChange<TValue>> modifier, PointOrder? order = null) =>
        Subscribe<T, TValue>(new LibraryDescriptor(key.Id, key.Contract, "modifier"), modifier, order);
    /// <summary>Listen for a declared provider's facts. Dispose the returned registration to stop listening.</summary>
    public LibrarySubscription Subscribe<T>(LibraryNotice<T> key, Action<T> observer, PointOrder? order = null) =>
        Subscribe<T, bool>(new LibraryDescriptor(key.Id, key.Contract, "notice"), observer, order);
    /// <summary>Request a read-only observation during setup. Check the subscription's <c>Readiness</c> before relying on it.
    /// In 33.7 the supported sample is a signed weather timestamp on qualified dedicated servers.</summary>
    public LibrarySubscription Observe<T>(LibraryObservation<T> key, Action<T> observer, int priority = 0) =>
        Subscribe<T, bool>(new LibraryDescriptor(key.Id, key.Contract, "function"), observer, new PointOrder { Priority = priority });
    /// <summary>Register a before-hook on an imported <c>gameFunction</c>. Higher <paramref name="priority"/> runs first.
    /// Return <see cref="LibraryGameChange{TRequest, TReply}.Pass"/>, <see cref="LibraryGameChange{TRequest, TReply}.Edit"/>
    /// (requires <c>edit</c> mode) or <see cref="LibraryGameChange{TRequest, TReply}.Cancel"/> (requires <c>cancel</c> mode).</summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="key">Generated contract key for the imported <c>gameFunction</c> member.</param>
    /// <param name="handler">Consumer-owned callback returning a before-hook verdict.</param>
    /// <param name="priority">Ordering priority; higher values run earlier. Default is <c>0</c>.</param>
    /// <returns>An owner-bound subscription. Dispose it to unregister the hook.</returns>
    public LibrarySubscription Before<TRequest, TReply>(
        LibraryGameFunction<TRequest, TReply> key,
        Func<TRequest, LibraryGameChange<TRequest, TReply>> handler,
        int priority = 0) =>
        Subscribe<TRequest, TReply>(
            new LibraryDescriptor(key.Id, key.Contract, LibraryGameHooks.Kind),
            handler,
            new PointOrder { Priority = priority });
    /// <summary>Register an after-hook on an imported <c>gameFunction</c>. After-hooks run in reverse order after the
    /// original or winning override produces an accepted reply, and are skipped when cancelled by a before-hook.</summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="key">Generated contract key for the imported <c>gameFunction</c> member.</param>
    /// <param name="handler">Consumer-owned callback receiving the effective request and accepted reply.</param>
    /// <param name="priority">Ordering priority paired with before-hooks (runs in reverse order). Default is <c>0</c>.</param>
    /// <returns>An owner-bound subscription. Dispose it to unregister the hook.</returns>
    public LibrarySubscription After<TRequest, TReply>(
        LibraryGameFunction<TRequest, TReply> key,
        Action<TRequest, TReply> handler,
        int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe<TRequest, TReply>(
            new LibraryDescriptor(key.Id, key.Contract, LibraryGameHooks.Kind),
            LibraryGameHooks.Rebind<LibraryGameAfter<TRequest, TReply>>(handler),
            new PointOrder { Priority = priority });
    }
    /// <summary>Register a final read-only observation hook on an imported <c>gameFunction</c>. Observe-hooks run
    /// after completion, including after a successful before-hook cancellation, and cannot escalate to mutations.</summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="key">Generated contract key for the imported <c>gameFunction</c> member.</param>
    /// <param name="handler">Consumer-owned read-only callback receiving the effective request and final reply.</param>
    /// <param name="priority">Ordering priority; higher values run earlier. Default is <c>0</c>.</param>
    /// <returns>An owner-bound subscription. Dispose it to unregister the hook.</returns>
    public LibrarySubscription Observe<TRequest, TReply>(
        LibraryGameFunction<TRequest, TReply> key,
        Action<TRequest, TReply> handler,
        int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe<TRequest, TReply>(
            new LibraryDescriptor(key.Id, key.Contract, LibraryGameHooks.Kind),
            LibraryGameHooks.Rebind<LibraryGameObserve<TRequest, TReply>>(handler),
            new PointOrder { Priority = priority });
    }
    /// <summary>Register an override hook on an imported <c>gameFunction</c>. The latest eligible override runs
    /// instead of the original and receives a single-use <see cref="LibraryOriginal{TRequest, TReply}"/> handle
    /// to invoke the provider's original implementation at most once on the same thread.</summary>
    /// <typeparam name="TRequest">Portable request shape declared in the member contract.</typeparam>
    /// <typeparam name="TReply">Portable reply shape declared in the member contract.</typeparam>
    /// <param name="key">Generated contract key for the imported <c>gameFunction</c> member.</param>
    /// <param name="handler">Consumer-owned callback returning a validated <see cref="LibraryAnswer{T}"/>.</param>
    /// <param name="priority">Ordering hint recorded on the registration; the latest eligible override wins. Default is <c>0</c>.</param>
    /// <returns>An owner-bound subscription. Dispose it to unregister the override.</returns>
    public LibrarySubscription Override<TRequest, TReply>(
        LibraryGameFunction<TRequest, TReply> key,
        Func<TRequest, LibraryOriginal<TRequest, TReply>, LibraryAnswer<TReply>> handler,
        int priority = 0) =>
        Subscribe<TRequest, TReply>(
            new LibraryDescriptor(key.Id, key.Contract, LibraryGameHooks.Kind),
            handler,
            new PointOrder { Priority = priority });
    private LibrarySubscription Subscribe<T, TValue>(LibraryDescriptor descriptor, Delegate handler, PointOrder? order)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Client?.Subscribe<T, TValue>(descriptor, handler, order ?? PointOrder.Default)
            ?? new(LibraryStatus.Unavailable);
    }

    /// <summary>Queue a synchronous action for the next local tick. A world change, retired participant,
    /// withdrawn subscription or failed scheduling member discards the work. A connection-scoped query
    /// or an advanced action callback cannot schedule work through this local queue.</summary>
    public LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action) =>
        Client?.Post(world, action ?? throw new ArgumentNullException(nameof(action))) ?? LibraryStatus.Unavailable;
}

internal readonly record struct LibraryDescriptor(string Id, string Contract, string Kind);

internal interface ILibraryClient
{
    bool MayReceiveEvent { get; }
    bool TryEnterEvent();
    void LeaveEvent();
    LibraryWorld Capture();
    string? Origin { get; }
    string? Caller { get; }
    LibraryToken<T, R> Declare<T, R>(LibraryDescriptor key, Delegate? implementation, ILibraryRegistration? source = null);
    LibraryToken<T, R> Bind<T, R>(LibraryDescriptor key);
    LibrarySubscription Subscribe<T, R>(LibraryDescriptor key, Delegate handler, PointOrder order);
    LibraryStatus Post(LibraryWorld world, Action<LibraryWorld> action);
}

internal interface ILibraryRegistration : IDisposable
{
    LibraryStatus Status { get; }
    LibraryReadiness Readiness => LibraryReadiness.From(Status);
}

// A frozen product never holds a live call. Kiln.Blocks supplies evidence only after
// application and only to the existing binding of the block's consumer.
internal interface ILibraryProduct
{
    bool Matches(ModContext consumer, string id, string contract);
    bool Current { get; }
}

internal interface ILibraryInvocation<T, R>
{
    LibraryStatus Status { get; }
    LibraryResult<R> Run(LibraryWorld world, T input, R initial, ILibraryProduct? product = null);
}

// The broker owns live rights. An escaped key, token or disposal handle cannot retain an assembly load context.
internal readonly struct LibraryToken<T, R>
{
    private readonly WeakReference<ILibraryInvocation<T, R>>? _right;
    private readonly LibraryStatus _status;
    private readonly string? _reason;

    internal LibraryToken(ILibraryInvocation<T, R> right) => _right = new(right);
    internal LibraryToken(LibraryStatus status, string? reason = null) { _status = status; _reason = reason; }
    internal LibraryStatus Status => _right is null ? _status :
        _right.TryGetTarget(out var right) ? right.Status : LibraryStatus.StaleGeneration;
    internal string Reason => _reason ?? LibraryReasons.Text(Status);
    internal LibraryResult<R> Run(LibraryWorld world, T input, R initial, ILibraryProduct? product = null) =>
        _right is not null && _right.TryGetTarget(out var right) ? right.Run(world, input, initial, product) : new(Status);
}

// A public callback can run synchronously in a genuine tick, even in the very same mod. Strip its
// action authority for the entire callback tree. Ordinary events and Points remain open to every mod.
internal static class LibraryExecution
{
    [ThreadStatic] internal static bool Verified;
    [ThreadStatic] internal static bool InObservation;
    [ThreadStatic] internal static bool ReadOnly;

    // A synchronous notification may run in the middle of a world action. Keep this phase
    // independent of the current owner and public event authority, nested until full return.
    internal readonly struct Observation : IDisposable
    {
        private readonly SynchronizationContext? _previous;
        private readonly bool _outer;

        public Observation()
        {
            _previous = SynchronizationContext.Current;
            _outer = InObservation;
            InObservation = true;
            SynchronizationContext.SetSynchronizationContext(null);
        }

        public void Dispose()
        {
            InObservation = _outer;
            SynchronizationContext.SetSynchronizationContext(_previous);
        }
    }

    internal readonly struct Suspension : IDisposable
    {
        private readonly bool _was;
        public Suspension() { _was = Verified; if (_was) Verified = false; }
        public void Dispose() { if (_was) Verified = true; }
    }
}
