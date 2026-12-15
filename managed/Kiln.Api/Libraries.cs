// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

[assembly: System.Reflection.AssemblyMetadata("Kiln.Library.Runtime.v1", "csharp/1/1/0.2.63")]

namespace Kiln;

/// <summary>Generated, public contract descriptions contain no permission or provider instance.</summary>
[Experimental("KILNX036")]
public readonly record struct LibraryCall<TRequest, TReply>(string Id, string Contract);

[Experimental("KILNX036")]
public readonly record struct LibraryDecision<T>(string Id, string Contract);

[Experimental("KILNX036")]
public readonly record struct LibraryModifier<T, TValue>(string Id, string Contract);

[Experimental("KILNX036")]
public readonly record struct LibraryNotice<T>(string Id, string Contract);

/// <summary>An advanced function's copied observation, with no address or implicit access.</summary>
[Experimental("KILNX036")]
public readonly record struct LibraryObservation<T>(string Id, string Contract);

[Experimental("KILNX036")]
public enum LibrarySubscriptionState { Unavailable, AcceptedPending, Ready, Closing, Disabled, Stale }

/// <summary>A snapshot of this registration. Revision changes when readiness changes. It is not an invocation grant.</summary>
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

[Experimental("KILNX036")]
public enum LibraryRole { None, Authority, Client }

[Experimental("KILNX036")]
public enum LibraryVote { Pass, Allow, Deny }

/// <summary>Pass preserves the current value. Refuse ends the chain without producing a value.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryChange<T>
{
    private LibraryChange(PointVerdict verdict, T value) { Verdict = verdict; Value = value; }
    internal PointVerdict Verdict { get; }
    internal T Value { get; }
    public static LibraryChange<T> Pass() => new(PointVerdict.Pass, default!);
    public static LibraryChange<T> Replace(T value) => new(PointVerdict.Set, value);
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
    public LibraryRole Role { get; }
    public LibraryStatus Status { get; }

    /// <summary>Compares the issuing owner, epoch, role and status. Equal tokens can both be expired.</summary>
    public bool Equals(LibraryWorld other) => ReferenceEquals(Stamp, other.Stamp) && Epoch == other.Epoch &&
        Role == other.Role && Status == other.Status;
    public override bool Equals(object? obj) => obj is LibraryWorld other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(
        Stamp is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Stamp), Epoch, Role, Status);
    public static bool operator ==(LibraryWorld left, LibraryWorld right) => left.Equals(right);
    public static bool operator !=(LibraryWorld left, LibraryWorld right) => !left.Equals(right);
}

/// <summary>A call bound to this consumer and this provider generation. No automatic retries or rebinding.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryBinding<TRequest, TReply>
{
    private readonly LibraryToken<TRequest, TReply> _token;
    internal LibraryBinding(LibraryToken<TRequest, TReply> token) => _token = token;
    public LibraryStatus Status => _token.Status;
    public string Reason => _token.Reason;
    public LibraryResult<TReply> TryCall(LibraryWorld world, TRequest request) => _token.Run(world, request, default!);
    internal LibraryResult<TReply> QueryProduct(LibraryWorld world, TRequest request, ILibraryProduct product) =>
        _token.Run(world, request, default!, product);
}

[Experimental("KILNX036")]
public readonly struct LibraryDecisionSource<T>
{
    private readonly LibraryToken<T, bool> _token;
    internal LibraryDecisionSource(LibraryToken<T, bool> token) => _token = token;
    /// <summary>Ask voters. The owner still enforces mandatory policy before taking action.</summary>
    public LibraryResult<bool> Decide(LibraryWorld world, T subject) => _token.Run(world, subject, false);
}

[Experimental("KILNX036")]
public readonly struct LibraryModifierSource<T, TValue>
{
    private readonly LibraryToken<T, TValue> _token;
    internal LibraryModifierSource(LibraryToken<T, TValue> token) => _token = token;
    public LibraryResult<TValue> Apply(LibraryWorld world, T subject, TValue initial) => _token.Run(world, subject, initial);
}

[Experimental("KILNX036")]
public readonly struct LibraryNoticeSource<T>
{
    private readonly LibraryToken<T, bool> _token;
    internal LibraryNoticeSource(LibraryToken<T, bool> token) => _token = token;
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
    public LibraryStatus Status => _registration is null ? _status :
        _registration.TryGetTarget(out var row) ? row.Status : LibraryStatus.StaleGeneration;
    public string Reason => _reason ?? LibraryReadiness.Describe(Status);
    public void Dispose()
    {
        if (_registration is not null && _registration.TryGetTarget(out var row)) row.Dispose();
    }
}

/// <summary>Declare and bind during OnLoad. Use only during an authorized world tick or explicitly scoped work.
/// A missing optional integration returns an unavailable handle with a reason.</summary>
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

    public LibraryWorld World => Client?.Capture() ?? default;
    /// <summary>Initial owner of the current action, if any.</summary>
    public string? Origin => Client?.Origin;
    /// <summary>Immediate invoker of this handler, if any.</summary>
    public string? Caller => Client?.Caller;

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
    public LibraryBinding<TRequest, TReply> Bind<TRequest, TReply>(LibraryCall<TRequest, TReply> key) =>
        new(Client?.Bind<TRequest, TReply>(new(key.Id, key.Contract, "call")) ?? default);

    public LibraryDecisionSource<T> Define<T>(LibraryDecision<T> key) =>
        new(Setup.Declare<T, bool>(new(key.Id, key.Contract, "decision"), null));
    public LibraryModifierSource<T, TValue> Define<T, TValue>(LibraryModifier<T, TValue> key) =>
        new(Setup.Declare<T, TValue>(new(key.Id, key.Contract, "modifier"), null));
    public LibraryNoticeSource<T> Define<T>(LibraryNotice<T> key) =>
        new(Setup.Declare<T, bool>(new(key.Id, key.Contract, "notice"), null));

    public LibrarySubscription Subscribe<T>(LibraryDecision<T> key, Func<T, LibraryVote> vote, PointOrder? order = null) =>
        Subscribe<T, bool>(new LibraryDescriptor(key.Id, key.Contract, "decision"), vote, order);
    /// <summary>The callback receives the immutable subject, original value and current value, in that order.</summary>
    public LibrarySubscription Subscribe<T, TValue>(LibraryModifier<T, TValue> key, Func<T, TValue, TValue, LibraryChange<TValue>> modifier, PointOrder? order = null) =>
        Subscribe<T, TValue>(new LibraryDescriptor(key.Id, key.Contract, "modifier"), modifier, order);
    public LibrarySubscription Subscribe<T>(LibraryNotice<T> key, Action<T> observer, PointOrder? order = null) =>
        Subscribe<T, bool>(new LibraryDescriptor(key.Id, key.Contract, "notice"), observer, order);
    /// <summary>Request a synchronous, read-only function observation during setup. Both parties require Native access.</summary>
    public LibrarySubscription Observe<T>(LibraryObservation<T> key, Action<T> observer, int priority = 0) =>
        Subscribe<T, bool>(new LibraryDescriptor(key.Id, key.Contract, "function"), observer, new PointOrder { Priority = priority });
    private LibrarySubscription Subscribe<T, TValue>(LibraryDescriptor descriptor, Delegate handler, PointOrder? order) =>
        Client?.Subscribe<T, TValue>(descriptor, handler ?? throw new ArgumentNullException(nameof(handler)), order ?? PointOrder.Default)
            ?? new(LibraryStatus.Unavailable);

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
