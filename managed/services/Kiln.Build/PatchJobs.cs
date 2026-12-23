// SPDX-License-Identifier: MIT
// Patch jobs (since 0.2.0-dev.32.18): a BuildJob that walks only the blocks of a BuildPatchSet, through Build.ApplyPatchStep
// (Patches.cs), on the jobs' shared budget or its own pace. Everything else (pausing, cancel, rollback, holds, the one
// history entry) is the job's.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

public sealed partial class BuildJob
{
    private readonly BuildPatchSet? _patches;

    internal BuildJob(BuildPatchSet set, BuildOptions options, ModContext? lifetime) : this(set.Bounds, static (_, v) => v, options, lifetime)
    {
        _patches = set;
        // The journal keeps each changed block whole, so the job records at most the set's blocks.
        var recorded = (long)set.Blocks * set.CellsPerBlock;
        var depth = Journal.Depth(_transaction.Owner);
        _notUndoable = depth.Entries == 0 ? $"{_transaction.Owner} keeps no edit history (Entries = 0)"
            : recorded > depth.Cells ? $"the job can record {recorded} cells, above {_transaction.Owner}'s history limit of {depth.Cells} cells; it stays undoable only while it is that owner's newest edit"
            : "";
        Set(BuildJobState.Waiting, "waiting for a server tick");
    }

    // the cells of the selection: the box's, or the set's
    private long Total => _patches?.Cells ?? _box.Count;

    // A slice of a patch job: the next blocks of the set, as many whole blocks as the budget holds (a block is never split:
    // when the whole budget of the tick holds less than one, the first visit takes one). The budget is Tick's: the shared
    // one, or the job's own pace (a slice of SliceBudget's size). Every successful end goes through Finish(true, true), so
    // holds keep the edit open and the next visit asks again.
    private int PatchSlice(int budget, bool split)
    {
        var set = _patches!;
        if (set.Finished) { Finish(true, true); return 0; }
        var per = set.CellsPerBlock;
        var blocks = budget / per;
        if (blocks == 0)
        {
            if (!split) return 0;  // the rest of this tick's budget holds no whole block
            blocks = 1;
        }
        Build.PatchStep step;
        try { step = Build.ApplyPatchStep(set, blocks, _transaction.Options); }
        catch (BuildException)
        {
            // A writer can fault after a prefix committed and was added to the rollback journal.
            _offset = set.CellsDone;
            _changed = set.Progress.CellsChanged;
            throw;
        }
        if (step.Done == 0 && step.Waiting)
        {
            Set(BuildJobState.Waiting, "waiting for voxel tiles");
            if (TileWaitExpired()) BeginRollback("the voxel tiles did not stream in in time");
            return 0;
        }
        if (step.Refused)
        {
            BeginRollback(set.Progress.Reason);
            return blocks * per;
        }
        _offset = set.CellsDone; _changed += step.Changed;
        Set(BuildJobState.Running, "");
        if (!step.Verified) BeginRollback("the write was not verified");
        else if (_cancel) BeginRollback("canceled");
        else if (set.Finished && !_transaction.PendingWater) Finish(true, true);
        _loadingSince = null;
        return step.Done * per;
    }
}

public static partial class Build
{
    /// <summary>Queues a job that applies a <see cref="BuildPatchSet"/>: like <see cref="StartJob"/>, on the jobs' shared
    /// budget (<see cref="JobSettings"/>, whole blocks of <see cref="BuildPatchSet.BlockEdge"/> cubed cells each), but it
    /// walks only the set's blocks, in the set's order, and calls no kernel: the set holds the cells. Each slice is one
    /// <see cref="ApplyPatches"/> call of the job's own transaction, so a successful job makes one history entry; failure and
    /// cancellation roll back in budgeted slices (a later change wins). Cells added with an expected value that changed
    /// since are left as they are. <see cref="BuildPatchSet.Progress"/> counts those whose values also differ from the
    /// requested ones. The job owns the set: no
    /// <see cref="ApplyPatches"/> call or second job may apply it. No transaction, Journal=false, DryRun or Unloaded options,
    /// and no negative <see cref="BuildOptions.LoadTimeout"/> other than <see cref="Timeout.InfiniteTimeSpan"/> (no deadline
    /// for its tiles), as for <see cref="StartJob"/>. As a <see cref="StartJob"/> job, it can have its own pace
    /// (<see cref="BuildOptions.CellsPerTick"/>, <see cref="BuildOptions.MillisecondsPerTick"/>; a pace below one block
    /// still writes one whole block a tick), and <see cref="BuildJob.Hold"/> keeps its edit open for the caller's later
    /// calls. Since 0.2.0-dev.32.18.</summary>
    /// <exception cref="ArgumentException">Options a job cannot take, or a set made for another block edge than this world's
    /// grid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An own pace below 1 cell, or a time pace that is not finite and above
    /// 0.</exception>
    /// <exception cref="InvalidOperationException">The set is already being applied, or the server is stopping or runs no
    /// world.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="PatchesAvailable"/> is false.</exception>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) starts
    /// nothing and leaves the set unclaimed: the returned job is already completed and canceled. Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability(PatchesCapability), RequiresCapability("build.read"), RequiresCapability("build.write")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuildJob StartPatchJob(BuildPatchSet set, BuildOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.StartPatchJob", Assembly.GetCallingAssembly(), out var mod))
            return new BuildJob(set?.Bounds ?? default, options, set);
        ArgumentNullException.ThrowIfNull(set);
        Ensure("Build.StartPatchJob");
        if (!PatchesAvailable) throw ServiceCaps.Unavailable(PatchesCapability, "block patches cannot be applied on this game build");
        if (Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle)
            throw new InvalidOperationException("cannot start a build job while the server is stopping or no server world runs");
        var o = options ?? BuildOptions.Default;
        // StartJob's rule: a negative LoadTimeout means nothing, except Timeout.InfiniteTimeSpan, no deadline (TileWaitExpired)
        if (!o.Journal || o.Transaction is not null || (o.Flags & (BuildFlags.Unloaded | BuildFlags.DryRun)) != 0
            || (o.LoadTimeout < TimeSpan.Zero && o.LoadTimeout != Timeout.InfiniteTimeSpan))
            throw new ArgumentException("jobs require their own journal, loaded writes, a nonnegative timeout (or Timeout.InfiniteTimeSpan) " +
                                        "and no dry run", nameof(options));
        CheckPatchFlags(o);
        CheckEdge(set);
        CheckJobPace(o);  // StartJob's: an own pace below 1 cell or with a time not above 0 would never run
        if (ModContext.LateCall("Build.StartPatchJob", mod))  // the retired instance: the set stays unclaimed
        {
            set.CheckJobClaim();
            return new BuildJob(set.Bounds, o, set);
        }
        set.ClaimJob();
        EnsurePump();
        var job = new BuildJob(set, o, mod);
        Jobs.Add(job);
        return job;
    }
}
