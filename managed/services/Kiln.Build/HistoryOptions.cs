// SPDX-License-Identifier: MIT
// What one undo, redo or release may be asked to respect, and what the calls that can be refused answer (Kiln 1.0).
// The questions themselves are HistoryGate.cs.
namespace Kiln;

/// <summary>How one undo or redo goes: <see cref="Build.UndoWith(string?, TimeSpan?, BuildHistoryOptions)"/>,
/// <see cref="Build.RedoWith(string?, TimeSpan?, BuildHistoryOptions)"/>,
/// <see cref="Build.UndoEntryWith(long, TimeSpan?, BuildHistoryOptions)"/> and <see cref="Build.CheckUndo"/>. With nothing set it
/// behaves as the calls without options: it asks no zone and no base. Since 1.0.</summary>
public sealed record BuildHistoryOptions
{
    /// <summary>The player it is for: whom <see cref="RespectZones"/> asks the zones about. A player entity, or
    /// <see cref="Gameplay.Unowned"/> for nobody in particular; <see cref="EntityId.None"/> (the default) is never refused
    /// by a zone, as for edits (<see cref="BuildOptions.Actor"/>). It does not choose whose history is reversed: the owner
    /// argument does.</summary>
    public EntityId Actor { get; init; }

    /// <summary>Ask protected zones (<c>Gameplay.Protect</c>) about everything the reversal would write, as an edit with
    /// <see cref="BuildFlags.RespectZones"/> does: cells and water as building and terraforming, a prop put back as
    /// building, a prop removed as breaking. All of it is asked before the first write (one denied part refuses the whole
    /// reversal), and each part again right before its write. Off by default.</summary>
    public bool RespectZones { get; init; }

    /// <summary>Asked for every player base a part of the reversal touches, as <see cref="WaterOptions.BasePermission"/>:
    /// false refuses with <see cref="BuildRefusal.Base"/>. All of it is asked before the first write, and again right
    /// before each write (so also a base that appeared meanwhile). Null (the default): no check, and the reversal writes
    /// inside bases as it always did. It runs on the tick thread as the calling mod; an exception from it ends the run (the
    /// next one goes on). What it changes itself while it is asked counts as changed since the edit. It is dropped when that
    /// mod unloads: after that nothing that touches a base is written.</summary>
    public Func<PlayerBase, bool>? BasePermission { get; init; }

    /// <summary>Stops the reversal between two steps, on the tick. The entry keeps what is left, so the next undo or redo of
    /// it goes on. The task does not throw: its result has <see cref="BuildRefusal.Canceled"/> and the counts so far.
    /// Canceled before its turn, it writes nothing. A reversal that only still waits for a container's items to be given
    /// back has written everything, and is not stopped.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>This call's own pace in cells a tick, with the meaning and the check of
    /// <see cref="BuildOptions.CellsPerTick"/>. Null with <see cref="MillisecondsPerTick"/> null (the default): the pace the
    /// entry's edit had (a job's own; else the server's <see cref="BuildJobSettings.CellsPerTick"/>). Either one set
    /// replaces both for this call. Below 1 faults the call with <see cref="ArgumentOutOfRangeException"/>. Water keeps its
    /// own 128 steps a tick. While the server's tick rate is below <see cref="BuildJobSettings.MinimumTicksPerSecond"/>, a
    /// reversal with a pace of its own does one slice a tick of at most <see cref="BuildJobSettings.CellsPerTick"/>.</summary>
    public int? CellsPerTick { get; init; }

    /// <summary>This call's own time a tick in milliseconds, checked between slices, with the meaning and the check of
    /// <see cref="BuildOptions.MillisecondsPerTick"/>; see <see cref="CellsPerTick"/>. Must be finite and above 0.</summary>
    public double? MillisecondsPerTick { get; init; }

    /// <summary>What the options ask for, never null or empty.</summary>
    public string DisplayName => "undo/redo"
        + (Actor.IsNone ? "" : $" for entity {Actor.Value}")
        + (RespectZones ? ", respecting zones" : "")
        + (BasePermission is null ? "" : ", checking bases")
        + (CellsPerTick is { } cells ? $", {cells} cells a tick" : "")
        + (MillisecondsPerTick is { } ms ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $", {ms} ms a tick") : "");
}

/// <summary>What <see cref="Build.CheckUndo"/> answered. Since 1.0.</summary>
/// <param name="Id">The entry that was asked about.</param>
/// <param name="Found">History has the entry, on the undo or the redo list.</param>
/// <param name="Redo">It is on the redo list: the question was about a redo.</param>
/// <param name="Refusal">Why it would be refused now; <see cref="BuildRefusal.None"/> when it would not.</param>
/// <param name="Zone">The denying zone (<see cref="BuildRefusal.Zone"/>) or the base's altar
/// (<see cref="BuildRefusal.Base"/>); <see cref="uint.MaxValue"/> when the zones or bases could not be checked.</param>
/// <param name="RefusedAt">The box of the part that was refused; null when nothing was.</param>
public sealed record UndoCheckResult(long Id, bool Found, bool Redo, BuildRefusal Refusal, uint Zone, CellBox? RefusedAt) : IKilnResult
{
    internal string? Label { get; init; }
    internal string? Why { get; init; }

    /// <summary>The entry is there and nothing refuses it now.</summary>
    public bool Ok => Found && Refusal == BuildRefusal.None && Why is null;

    /// <summary>Why not, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason => Why ?? (!Found ? $"history has no entry {Id}" : HistoryRefusal.Words(Refusal, Zone));

    /// <summary>The entry's label, else its number; never null or empty.</summary>
    public string DisplayName => string.IsNullOrEmpty(Label) ? $"history entry {Id}" : Label;
}

/// <summary>What <see cref="Build.ReleaseWith(CellBox, BuildOptions)"/> did. Since 1.0.</summary>
/// <param name="Box">The cells the call named.</param>
/// <param name="Chunks">The 16 m chunks released.</param>
/// <param name="Refusal">Why nothing was released; <see cref="BuildRefusal.None"/> when it was not refused.</param>
/// <param name="Zone">The denying zone (<see cref="BuildRefusal.Zone"/>); <see cref="uint.MaxValue"/> when the zones could
/// not be checked.</param>
public sealed record BuildReleaseResult(CellBox Box, long Chunks, BuildRefusal Refusal, uint Zone) : IKilnResult
{
    internal string? Why { get; init; }

    /// <summary>It was not refused: the chunks were released, or it was a dry run.</summary>
    public bool Ok => Refusal is BuildRefusal.None or BuildRefusal.DryRun;

    /// <summary>Why nothing was released, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason => Why ?? HistoryRefusal.Words(Refusal, Zone);

    /// <summary>The kept terrain that was asked about; never null or empty.</summary>
    public string DisplayName => $"kept terrain at {Box}";
}
