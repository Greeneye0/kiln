// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Presence is independent of the value. In particular, a present null differs from an absent field.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryOptional<T>(T value)
{
    public bool HasValue { get; } = true;
    public T Value => HasValue ? value : throw new InvalidOperationException("The field is absent.");
}

/// <summary>An immutable copy of a portable sequence. Individual contracts can set a lower limit.</summary>
[Experimental("KILNX036")]
public sealed class LibraryBytes
{
    private readonly byte[] _data;
    public LibraryBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 65536) throw new ArgumentOutOfRangeException(nameof(bytes));
        _data = bytes.ToArray();
    }
    public int Length => _data.Length;
    public ReadOnlySpan<byte> Span => _data;
}

/// <summary>Failure codes are stable. Never retry a call with an uncertain outcome automatically.</summary>
[Experimental("KILNX036")]
public enum LibraryStatus
{
    Unavailable = 0, Success = 1, Rejected = 2, Pending = 3, UnauthorizedOrigin = 4, EffectViolation = 5,
    WrongRole = 6, WrongThread = 7, StaleGeneration = 8, Reentrant = 9, DepthExceeded = 10,
    InvalidRequest = 11, InvalidResponse = 12, ProviderFault = 13, ContractMismatch = 14, QueueFull = 15,
}

[Experimental("KILNX036")]
public enum LibraryOutcome { NeverEntered, Completed, Uncertain }

/// <summary>A provider can answer a request or refuse it. Only the broker can report a transport or lifecycle failure.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryAnswer<T>
{
    private LibraryAnswer(LibraryStatus status, T value) { Status = status; Value = value; }
    internal LibraryStatus Status { get; }
    internal T Value { get; }
    public static LibraryAnswer<T> Accept(T value) => new(LibraryStatus.Success, value);
    public static LibraryAnswer<T> Reject() => new(LibraryStatus.Rejected, default!);
}

/// <summary>A copied value or a bounded failure. No exceptions or provider references cross the boundary.</summary>
[Experimental("KILNX036")]
public readonly struct LibraryResult<T>
{
    private readonly T _value;
    internal LibraryResult(LibraryStatus status, T value = default!) { Status = status; _value = value; }
    public LibraryStatus Status { get; }
    public bool Succeeded => Status == LibraryStatus.Success;
    public T Value => Succeeded ? _value : throw new InvalidOperationException(Reason);
    public LibraryOutcome Outcome => Status switch
    {
        LibraryStatus.Success or LibraryStatus.Rejected => LibraryOutcome.Completed,
        LibraryStatus.InvalidResponse or LibraryStatus.ProviderFault => LibraryOutcome.Uncertain,
        _ => LibraryOutcome.NeverEntered,
    };
    public string Reason => LibraryReasons.Text(Status);
    public string Remedy => LibraryReasons.Remedy(Status);
}

internal static class LibraryReasons
{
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
        LibraryStatus.InvalidResponse or LibraryStatus.ProviderFault => "Verify the effect before taking further action. Do not replay.",
        LibraryStatus.InvalidRequest or LibraryStatus.Rejected => "Check the input and provider policy.",
        LibraryStatus.ContractMismatch or LibraryStatus.Unavailable => "Check the dependency, member range and pinned contract.",
        LibraryStatus.Reentrant or LibraryStatus.DepthExceeded => "Remove the call cycle or shorten the chain.",
        LibraryStatus.StaleGeneration => "Obtain a new binding and world at an authorized entry.",
        LibraryStatus.QueueFull => "Reduce the number of pending scoped actions.",
        _ => "Wait for an authorized tick in the correct world and role.",
    };
}
