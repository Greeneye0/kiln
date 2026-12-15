// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Presence is independent of the value. In particular, a present null differs from an absent field.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryOptional<T>(T value)
{
    /// <summary>True when the field was supplied, including an explicitly supplied null.</summary>
    public bool HasValue { get; } = true;
    /// <summary>The supplied value. Reading an absent field throws <see cref="InvalidOperationException"/>.</summary>
    public T Value => HasValue ? value : throw new InvalidOperationException("The field is absent.");
}

/// <summary>An immutable copy of a portable sequence. Individual contracts can set a lower limit.</summary>
[Experimental("KILNX036")]
public sealed class LibraryBytes
{
    private readonly byte[] _data;
    /// <summary>Copies up to 65,536 bytes. The caller can reuse its buffer after construction.</summary>
    public LibraryBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 65536) throw new ArgumentOutOfRangeException(nameof(bytes));
        _data = bytes.ToArray();
    }
    /// <summary>Number of bytes in this copy.</summary>
    public int Length => _data.Length;
    /// <summary>Read-only view of the stored bytes with no additional copy.</summary>
    public ReadOnlySpan<byte> Span => _data;
}

/// <summary>Failure codes are stable. Never retry a call with an uncertain outcome automatically.</summary>
[Experimental("KILNX036")]
public enum LibraryStatus
{
    /// <summary>The integration or a required input is unavailable. A default result has this status.</summary>
    Unavailable = 0,
    /// <summary>The operation succeeded or the registration is ready.</summary>
    Success = 1,
    /// <summary>The provider or an ordered rule deliberately declined the request.</summary>
    Rejected = 2,
    /// <summary>Publication or application of a required input is still pending.</summary>
    Pending = 3,
    /// <summary>The executing owner or callback cannot use this operation in the current context.</summary>
    UnauthorizedOrigin = 4,
    /// <summary>A read-only call chain attempted an operation with a stronger effect.</summary>
    EffectViolation = 5,
    /// <summary>The active world role differs from the one required by this member.</summary>
    WrongRole = 6,
    /// <summary>The operation needs an eligible tick thread and phase.</summary>
    WrongThread = 7,
    /// <summary>The registration, owner or world has been retired or replaced.</summary>
    StaleGeneration = 8,
    /// <summary>This member is already executing on the current call path.</summary>
    Reentrant = 9,
    /// <summary>Another nested call or input would exceed the bounded call depth.</summary>
    DepthExceeded = 10,
    /// <summary>The input failed the declared shape or value bounds.</summary>
    InvalidRequest = 11,
    /// <summary>A handler returned a value or verdict outside the contract.</summary>
    InvalidResponse = 12,
    /// <summary>The operation failed inside a provider or listener callback.</summary>
    ProviderFault = 13,
    /// <summary>The key or compiled contract does not match the selected declaration.</summary>
    ContractMismatch = 14,
    /// <summary>The owner's queue of world-scoped work is full. The new work was refused.</summary>
    QueueFull = 15,
}

/// <summary>Whether this attempt reached an implementation and produced a conclusive reply.</summary>
[Experimental("KILNX036")]
public enum LibraryOutcome
{
    /// <summary>The broker refused entry before calling any author code for this request.</summary>
    NeverEntered,
    /// <summary>The operation returned an answer or a deliberate domain refusal.</summary>
    Completed,
    /// <summary>A callback ran, but its reply cannot be used. Verify effects before taking further action.</summary>
    Uncertain,
}

/// <summary>A provider can answer a request or refuse it. Only the broker can report a transport or lifecycle failure.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryAnswer<T>
{
    private LibraryAnswer(LibraryStatus status, T value) { Status = status; Value = value; }
    internal LibraryStatus Status { get; }
    internal T Value { get; }
    /// <summary>Return a value for Kiln to validate against the reply contract.</summary>
    public static LibraryAnswer<T> Accept(T value) => new(LibraryStatus.Success, value);
    /// <summary>Decline the request without faulting the provider.</summary>
    public static LibraryAnswer<T> Reject() => new(LibraryStatus.Rejected, default!);
}

/// <summary>A copied value or a bounded failure. No exceptions or provider references cross the boundary.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryResult<T>
{
    private readonly T _value;
    private readonly bool _interrupted;
    internal LibraryResult(LibraryStatus status, T value = default!, bool interrupted = false)
    {
        Status = status;
        _value = value;
        _interrupted = interrupted;
    }
    /// <summary>Stable result code for this attempt. Check <see cref="Outcome"/> before considering a retry.</summary>
    public LibraryStatus Status { get; }
    /// <summary>True when a validated reply is available through <see cref="Value"/>.</summary>
    public bool Succeeded => Status == LibraryStatus.Success;
    /// <summary>The validated reply. Throws <see cref="InvalidOperationException"/> if the attempt failed.</summary>
    public T Value => Succeeded ? _value : throw new InvalidOperationException(Reason);
    /// <summary>Check this before deciding how to handle an unavailable or stale result.
    /// Losing the required proof during execution differs from a failed admission.</summary>
    public LibraryOutcome Outcome => _interrupted ? LibraryOutcome.Uncertain : Status switch
    {
        LibraryStatus.Success or LibraryStatus.Rejected => LibraryOutcome.Completed,
        LibraryStatus.InvalidResponse or LibraryStatus.ProviderFault => LibraryOutcome.Uncertain,
        _ => LibraryOutcome.NeverEntered,
    };
    /// <summary>Human-readable explanation of the result, including interrupted calls. Branch on <see cref="Status"/>.</summary>
    public string Reason => !_interrupted ? LibraryReasons.Text(Status) :
        Status == LibraryStatus.StaleGeneration ? "The world or registration changed during this request." :
        "A required input changed during this request.";
    /// <summary>Suggested recovery step for the caller, or an empty string on success.</summary>
    public string Remedy => _interrupted ? LibraryReasons.UncertainRemedy : LibraryReasons.Remedy(Status);
}

internal static class LibraryReasons
{
    internal const string UncertainRemedy = "Verify the effect before taking further action. Do not replay.";
    internal const string ReentryRemedy = "Finish the active call before invoking the same member again.";
    internal const string DepthRemedy = "Shorten the call chain. At most 32 calls can be active at once.";
    internal static string Text(LibraryStatus status) => status switch
    {
        LibraryStatus.Success => "Completed.",
        LibraryStatus.Rejected => "The provider declined this request.",
        LibraryStatus.Pending => "The registration or world is not ready.",
        LibraryStatus.UnauthorizedOrigin => "The executing owner or action origin has no grant.",
        LibraryStatus.EffectViolation => "A read-only operation cannot start a mutation.",
        LibraryStatus.WrongRole => "This world does not have the requested role.",
        LibraryStatus.WrongThread => "This operation requires the owning tick.",
        LibraryStatus.StaleGeneration => "The binding, participant or world has retired.",
        LibraryStatus.Reentrant => "The member is already active on this call path.",
        LibraryStatus.DepthExceeded => "This call exceeds the maximum nesting depth.",
        LibraryStatus.InvalidRequest => "The input violates the declared contract.",
        LibraryStatus.InvalidResponse => "The provider returned an invalid answer.",
        LibraryStatus.ProviderFault => "The provider failed during this request.",
        LibraryStatus.ContractMismatch => "This key does not match the declared contract.",
        LibraryStatus.QueueFull => "The owner's scoped work queue is full.",
        _ => "This integration is unavailable.",
    };

    internal static string Remedy(LibraryStatus status) => status switch
    {
        LibraryStatus.Success => "",
        LibraryStatus.InvalidResponse or LibraryStatus.ProviderFault => UncertainRemedy,
        LibraryStatus.InvalidRequest or LibraryStatus.Rejected => "Check the input and provider policy.",
        LibraryStatus.ContractMismatch or LibraryStatus.Unavailable => "Check the dependency, member range and pinned contract.",
        LibraryStatus.Reentrant => ReentryRemedy,
        LibraryStatus.DepthExceeded => DepthRemedy,
        LibraryStatus.StaleGeneration => "Obtain a new binding and world at an authorized entry.",
        LibraryStatus.QueueFull => "Reduce the number of pending scoped actions.",
        _ => "Wait for an authorized tick in the correct world and role.",
    };
}
