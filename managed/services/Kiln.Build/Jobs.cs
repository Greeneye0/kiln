// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>One server-wide job budget, shared by every mod and job. Since 0.2.0-dev.32.18 a job given its own pace
/// (<see cref="BuildOptions.CellsPerTick"/> or <see cref="BuildOptions.MillisecondsPerTick"/>) runs beside this budget
/// instead of sharing it. Since 0.2.0-dev.32.16.</summary>
public sealed record BuildJobSettings
{
    /// <summary>Maximum cells processed (including rollback) each tick. Default 8192. Since 0.2.0-dev.32.18 each undo or
    /// redo also goes at most this many cells a tick (its own pace, beside the jobs' shared budget), in whole engine
    /// blocks; since 1.0 the undo and redo of a paced job's entry keep that job's pace instead.</summary>
    public int CellsPerTick { get; init; } = 8192;
    /// <summary>Pause writes/rollback when the observed tick rate is below this. Zero disables the pause. Default 15 Hz.
    /// Undo and redo never pause; since 1.0 one with a pace of its own does at most one slice of
    /// <see cref="CellsPerTick"/> cells a tick while the rate is below this.</summary>
    public double MinimumTicksPerSecond { get; init; } = 15;
    /// <summary>Server-wide bound on recorded history cells across every owner (undo and redo), on top of each owner's
    /// <see cref="BuildHistoryDepth"/>. Over it, the globally oldest entries are evicted, never an owner's newest.
    /// Default 96 Mi cells; must not be negative. Since 0.2.0-dev.32.16.</summary>
    public long HistoryCells { get; init; } = 96L << 20;
    /// <summary>Never-null UI name.</summary>
    public string DisplayName => $"{CellsPerTick} cells per tick";
}

/// <summary>A job's current state. Since 0.2.0-dev.32.16.</summary>
public enum BuildJobState
{
    /// <summary>Waiting for a tick or streamed tiles.</summary>
    Waiting,
    /// <summary>Applying slices.</summary>
    Running,
    /// <summary>Paused by the server tick-rate guard.</summary>
    Paused,
    /// <summary>Reverting the written part.</summary>
    RollingBack,
    /// <summary>The result is ready.</summary>
    Completed,
}

/// <summary>A job progress snapshot. Since 0.2.0-dev.32.16.</summary>
/// <param name="TotalCells">Selection size.</param>
/// <param name="CellsProcessed">Cells in completed slices before rollback.</param>
/// <param name="CellsChanged">Cells changed by slices that returned a result; a throwing partial native write is not counted.</param>
/// <param name="State">Current state.</param>
/// <param name="Reason">Why waiting/paused/rolling back; empty otherwise.</param>
public sealed record BuildJobProgress(long TotalCells, long CellsProcessed, long CellsChanged, BuildJobState State, string Reason)
{
    /// <summary>Known when the job starts: it can record more cells than its owner's history keeps (or the owner keeps no
    /// history), so it stays undoable only while it is that owner's newest entry. The job still runs. Since 0.2.0-dev.32.16.</summary>
    public bool NotUndoable { get; init; }
    /// <summary>Why <see cref="NotUndoable"/> is set; empty otherwise. Never null. Since 0.2.0-dev.32.16.</summary>
    public string NotUndoableReason { get; init; } = "";
    /// <summary>Never-null UI name.</summary>
    public string DisplayName => $"{CellsProcessed}/{TotalCells} cells ({State})";
}

/// <summary>The terminal outcome, also for a failed kernel or tile timeout (Completed never faults).
/// Since 0.2.0-dev.32.16.</summary>
/// <param name="Succeeded">Every slice was verified.</param>
/// <param name="Canceled">Cancel was requested (also on mod unload).</param>
/// <param name="RollbackComplete">No conflict or failure prevented rollback; true for success too.</param>
/// <param name="JournalId">Successful edit id, or the partial edit retained after an incomplete rollback.</param>
/// <param name="Reason">Empty on success, otherwise a refusal/failure reason.</param>
public sealed record BuildJobResult(bool Succeeded, bool Canceled, bool RollbackComplete, long JournalId, string Reason)
{
    /// <summary>Same as <see cref="BuildJobProgress.NotUndoable"/>, decided when the job started. Since 0.2.0-dev.32.16.</summary>
    public bool NotUndoable { get; init; }
    /// <summary>Why <see cref="NotUndoable"/> is set; empty otherwise. Never null. Since 0.2.0-dev.32.16.</summary>
    public string NotUndoableReason { get; init; } = "";
    /// <summary>How much the job wrote before it ended: <see cref="BuildJobProgress.CellsChanged"/> at that point (a
    /// throwing partial native write is not counted). A job that did not succeed put them back when
    /// <see cref="RollbackComplete"/>; otherwise some may remain, and <see cref="JournalId"/> undoes them. Since 1.0.</summary>
    public long CellsChanged { get; init; }
    /// <summary>Never-null outcome name.</summary>
    public string DisplayName => Succeeded ? "Completed" : Canceled ? "Canceled" : "Failed";
}

/// <summary>A sliced cell edit. Read Progress and await Completed; Cancel rolls back the written part, with later changes
/// winning. Only the server tick drives work; no background thread touches the world. Since 0.2.0-dev.32.16.</summary>
public sealed partial class BuildJob
{
    private readonly CellBox _box;
    private Func<CellPos, Voxel, Voxel>? _edit;
    private readonly BuildTransaction _transaction;
    private readonly ModContext? _mod;  // the mod the job's kernel runs as
    // The mod whose unload cancels it: _mod, and the calling mod of an await that had no mod on its thread.
    private readonly ModContext? _lifetime;
    // What a late call gets (Kiln 1.0, services/README.md "Late calls"): completed, canceled, and no member of it throws.
    private readonly bool _inert;
    private const string Unloaded = "the calling mod has unloaded";
    private readonly TaskCompletionSource<BuildJobResult> _completed = new();
    private JournalReversal? _rollback;
    private CellSlabs? _slabs;
    private long _offset, _changed;
    private bool _cancel, _rollbackRequested;
    private string _reason = "";
    private TimeSpan? _loadingSince;
    private readonly string _notUndoable;
    // The job's own pace (BuildOptions.CellsPerTick / MillisecondsPerTick, since 0.2.0-dev.32.18); null: it shares the
    // server's budget.
    private readonly EditPace? _pace;
    // Open holds (Hold, since 0.2.0-dev.32.18): the job finishes only when its cells are done and this is 0. Released
    // with Interlocked from any thread; read on the tick.
    private int _holds;
    internal BuildJob(CellBox box, Func<CellPos, Voxel, Voxel> edit, BuildOptions options, ModContext? lifetime)
    {
        _mod = ModContext.CurrentMod; _lifetime = lifetime;
        _box = box; _edit = edit; _transaction = new(options, lifetime, jobOwned: true);
        // the undo and redo of the entry it leaves go at this pace too (since 1.0)
        _transaction.Entry.Pace = _pace = EditPace.Of(options.CellsPerTick, options.MillisecondsPerTick);
        // Up front, from the box: a job records at most every cell of it. Over the owner's bound the entry survives only
        // while it is the owner's newest (neither bound evicts that), so say so now instead of refusing.
        var depth = Journal.Depth(_transaction.Owner);
        _notUndoable = depth.Entries == 0 ? $"{_transaction.Owner} keeps no edit history (Entries = 0)"
            : box.Count > depth.Cells ? $"the job can record {box.Count} cells, above {_transaction.Owner}'s history limit of {depth.Cells} cells; it stays undoable only while it is that owner's newest edit"
            : "";
        Set(BuildJobState.Waiting, "waiting for a server tick");
        _lifetime?.TryOnRetiring(Cancel);
    }
    internal BuildJob(CellBox box, BuildOptions? options, BuildPatchSet? set)  // inert: what a late call gets
    {
        _box = box; _patches = set; _inert = true; _cancel = true; _notUndoable = "";
        _transaction = BuildTransaction.Inert(options, jobOwned: true);
        Set(BuildJobState.Completed, Unloaded);
        _completed.SetResult(new(false, true, true, 0, Unloaded));
    }
    /// <summary>Latest immutable progress snapshot. Tick thread.</summary>
    public BuildJobProgress Progress { get; private set; }
    /// <summary>Terminal outcome; failures are returned with a Reason, not thrown.</summary>
    public Task<BuildJobResult> Completed => _completed.Task;
    /// <summary>Explicit options for additional Build calls (including props and pastes) to join this job. Those caller-driven
    /// calls are synchronous, not scheduled/budgeted. Refused once cancel/rollback begins or the job completes; the job
    /// alone commits this transaction. To make such calls on later ticks, after the cells are done, take a
    /// <see cref="Hold"/>. Since 0.2.0-dev.32.16.</summary>
    public BuildOptions Options => _transaction.Options;
    /// <summary>Never-null label of the edit.</summary>
    public string DisplayName => _transaction.DisplayName;
    /// <summary>Keeps the job open after its cells are written, so calls the caller makes with <see cref="Options"/> on later
    /// ticks (props removed in batches, say) still join the job's one history entry. The job completes, and commits that
    /// entry, once its cells are done and every hold is disposed; until then <see cref="Progress"/> reads
    /// <see cref="BuildJobState.Waiting"/> with the number of holds in its Reason. A hold changes nothing else: the job
    /// writes its cells at its usual pace, and <see cref="Cancel"/> (or the job's mod unloading) still rolls back the cells
    /// and every joined call, holds or not. Take as many as you like; each is released once (Dispose is idempotent, may run
    /// on any thread, and the job finishes on a later tick). A hold that is never disposed keeps the job open only until
    /// one of these ends it: <see cref="Cancel"/>; the job's own mod unloading (that cancels the job, as for any job); the
    /// holding mod unloading, when another mod took the hold (that releases the hold); or the server stopping (that ends
    /// every job unfinished, see <see cref="Completed"/>'s Reason). Tick thread. Since 0.2.0-dev.32.18.</summary>
    /// <returns>The hold; dispose it when your last call has joined.</returns>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) gets a
    /// hold that holds nothing, as every call does on the job a late <see cref="Build.StartJob"/> returned. Since 1.0.</remarks>
    /// <exception cref="InvalidOperationException">The job has completed, or its cancel or rollback has begun (no more
    /// calls can join it).</exception>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public IDisposable Hold()
    {
        if (_inert || !ModContext.TryCallerOrRetired("BuildJob.Hold", Assembly.GetCallingAssembly(), out var holder))
            return new JobHold(this, null, released: true);
        Services.RequireTickThread("BuildJob.Hold");
        if (Completed.IsCompleted) throw new InvalidOperationException("the build job has completed; a hold cannot reopen its edit");
        if (_cancel || _rollbackRequested) throw new InvalidOperationException("the build job is canceling or rolling back; no more edits can join it");
        if (ModContext.LateCall("BuildJob.Hold", holder)) return new JobHold(this, null, released: true);  // the retired instance
        Interlocked.Increment(ref _holds);
        var hold = new JobHold(this, holder is null || ReferenceEquals(holder, _lifetime) ? null : holder);
        // The job's own mod unloading cancels the job (Cancel); another mod's unload releases its holds.
        if (hold.Holder is not null && !hold.Holder.TryOnRetiring(hold.Dispose)) hold.Dispose();
        return hold;
    }
    private sealed class JobHold(BuildJob job, ModContext? holder, bool released = false) : IDisposable
    {
        private int _released = released ? 1 : 0;
        public ModContext? Holder { get; } = holder;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            if (Holder is not null) Holder.Retiring -= Dispose;
            Interlocked.Decrement(ref job._holds);
        }
    }
    // Whether holds keep the finished cells' edit open; says so in Progress. Tick thread.
    private bool HeldOpen()
    {
        var holds = Volatile.Read(ref _holds);
        if (holds <= 0) return false;
        Set(BuildJobState.Waiting, holds == 1 ? "the cells are done; waiting for 1 hold to be released"
            : $"the cells are done; waiting for {holds} holds to be released");
        return true;
    }
    // The job's own pace (since 0.2.0-dev.32.18): PumpJobs runs such a job beside the shared budget.
    internal bool OwnPace => _pace is not null;
    // An own-paced job's cells a tick: its CellsPerTick, or no cell bound when only its time paces it.
    internal int OwnCellsPerTick => _pace?.PerTick ?? int.MaxValue;
    // The next slice's budget out of what the visit has left (EditPace.Slice); a job with the server's pace has no time.
    private int SliceBudget(int left) => _pace?.Slice(left) ?? Math.Min(left, EditPace.MaxSliceCells);
    /// <summary>Requests compare-and-write rollback on subsequent ticks; idempotent. Tick thread.</summary>
    [TickThreadOnly]
    public void Cancel()
    {
        if (_inert) return;
        Services.RequireTickThread("BuildJob.Cancel");
        if (!Completed.IsCompleted) { _cancel = true; _transaction.Seal(); }
    }
    // Shutdown cannot wait for future world ticks. Settle the handle without carrying any old-world work into
    // another hosted session; the result explicitly says when rollback could not finish before the server stopped.
    internal void EndSession()
    {
        if (Completed.IsCompleted) return;
        if (_lifetime is not null) _lifetime.Retiring -= Cancel;
        var complete = !_transaction.Entry.HasContent && !_transaction.PendingWater;
        var taken = TakenBack();
        _transaction.Seal();
        _transaction.FinishJob(false);
        if (taken is not null) Events.Post(taken);
        _cancel = true;
        _edit = null;
        _reason = "server stopped before the build job could finish; no old-world writes will run in another session";
        Set(BuildJobState.Completed, _reason);
        _completed.TrySetResult(new(false, true, complete, 0, _reason)
            { NotUndoable = _notUndoable.Length > 0, NotUndoableReason = _notUndoable, CellsChanged = _changed });
    }
    // split: budget is the whole per-tick budget, so a block bigger than it may go in parts (CellSlabs). Since
    // 0.2.0-dev.32.18 a visit uses all of the budget it is given: more slices follow while it lasts, of whole blocks only
    // (a leftover smaller than the next block waits for the next tick). Since 1.0 a rollback's water goes at the pace of an
    // undo's (Build.TakeRollbackWater), where it took one step a visit: a job that had drained or filled a pool was minutes
    // rolling back. Water takes no cells of the budget; like one cell, so that the visit counts, when it did nothing else.
    internal int Tick(int budget, bool paused, bool split)
    {
        if (Completed.IsCompleted) return 0;
        var previous = ModAttribution.Capture();
        previous.SwitchTo(_mod);
        try
        {
            if (_transaction.PendingWater)
            {
                if (_cancel) _transaction.Seal();
                Set(BuildJobState.Waiting, "waiting for the transaction's water edit");
                return 0;
            }
            if (_rollbackRequested && _rollback is null) _rollback = Rollback();
            if (_cancel && _rollback is null) BeginRollback("canceled");
            if (paused) { _loadingSince = null; Set(BuildJobState.Paused, "server tick rate is below the configured minimum"); return 0; }
            // Count down a post-cut settle wait once per server tick so rollback never hangs before pouring water back.
            _rollback?.Settled();
            var used = 0;
            var water = false;
            var started = _pace?.Start() ?? 0;
            while (used < budget && !Completed.IsCompleted && !_transaction.PendingWater)
            {
                var rollingBack = _rollback is not null;
                var slice = SliceBudget(budget - used);
                var whole = split && used == 0;
                var count = rollingBack ? RollbackSlice(slice, whole) : WriteSlice(slice, whole);
                var wasWater = rollingBack && _rollback!.StepWasWater;
                if (wasWater) water |= count > 0; else used += count;
                // Stop at a wait or a change of phase (a rollback that began starts on the next visit).
                if (count == 0 || rollingBack != (_rollback is not null)) break;
                if (wasWater && !Build.TakeRollbackWater()) break;
                // A time pace (since 0.2.0-dev.32.18): checked between slices, never inside one.
                if (_pace?.TimeUp(started) == true) break;
            }
            return used == 0 && water ? 1 : used;
        }
        catch (Exception e)
        {
            if (_rollback is null) BeginRollback(e.Message);
            else { _reason += "; rollback: " + e.Message; Finish(false, false); }
            return budget; // charge attempted work even if a kernel/write threw
        }
        finally { previous.Restore(); }
    }
    private int RollbackSlice(int budget, bool split)
    {
        Set(BuildJobState.RollingBack, _reason);
        var count = _rollback!.Step(budget, split);
        if (_rollback.Done) Finish(false, _rollback.Result.Complete);
        else if (count == 0 && _rollback.NeedsRoom) { }  // the rest of this tick's budget holds no whole block
        else if (count == 0 && _rollback.WaitingToSettle) _loadingSince = null;  // wait after a cut never counts against LoadTimeout
        else if (count == 0 && TileWaitExpired())
        { _reason += _rollback.WaitingForWater ? "; rollback water did not become ready in time" : _rollback.WaitingForItems ? "; rollback could not give a container's items back in time" : "; rollback voxel tiles did not stream in in time"; Finish(false, false); }
        else if (count > 0) _loadingSince = null;
        return count;
    }
    private int WriteSlice(int budget, bool split)
    {
        if (_patches is not null) return PatchSlice(budget, split);  // a patch job walks only its set's blocks (PatchJobs.cs)
        _slabs ??= new(_box, Build.BlockEdge);
        if (_slabs.Finished) { Finish(true, true); return 0; }
        if (!_slabs.TryNext(budget, split, out var box)) return 0;  // the rest of this tick's budget holds no whole block
        var count0 = (int)box.Count;
        if (!Build.IsLoaded(box))
        {
            Set(BuildJobState.Waiting, "waiting for voxel tiles");
            if (TileWaitExpired()) BeginRollback("the voxel tiles did not stream in in time");
            return 0;
        }
        var before = Build.Read(box);
        var after = new Voxel[before.Length];
        var mask = new bool[before.Length];
        var any = false;
        // x fastest within the slice; slices go block by block, so the order across the job's box is unspecified
        for (int z = 0, i = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++)
        for (var x = 0; x < box.SizeX; x++, i++)
        {
            after[i] = _edit!(new CellPos(box.X + x, box.Y + y, box.Z + z), before[i]);
            any |= mask[i] = after[i] != before[i];
        }
        // A kernel or an editing handler can request cancel. Do not start another slice after the request.
        if (_cancel) { BeginRollback("canceled"); return count0; }
        // Address only the cells the kernel changed: a native write takes every addressed cell out of the transient
        // journal (or makes it this session's), which an unchanged cell must not be. A slice with no change writes nothing.
        var result = any ? Build.WriteIfUnchanged(box, after, before, _transaction.Options, mask)
            : new BuildResult(0, 0, true, false, box, 0, BuildRefusal.None);
        _slabs.Advance(box);
        _offset = _slabs.Done; _changed += result.CellsChanged;
        Set(BuildJobState.Running, "");
        if (result.Refused || !result.Verified || result.Refusal == BuildRefusal.DryRun)
            BeginRollback(result.Reason ?? "the write was not verified (or was a dry run)");
        else if (_cancel) BeginRollback("canceled");
        else if (_slabs.Finished && !_transaction.PendingWater) Finish(true, true);
        _loadingSince = null;
        return count0;
    }
    // A container a rollback puts back may take until the job's LoadTimeout (the caller's) to set up its inventory, the same
    // wait as its tiles get (since 0.2.0-dev.32.18).
    private JournalReversal Rollback() => new(_transaction.Entry) { ItemsTimeout = _transaction.Options.LoadTimeout, RollingBack = true };
    // What the rollback wrote, as one event of kind Undo (since 1.0; before, none): whoever follows the edits by their events
    // heard of every slice, so must hear that they were taken back. Null when it wrote nothing.
    private BuildEditEvent? TakenBack()
    {
        if (_rollback is null || !Events.HasSubscribers<BuildEditEvent>()) return null;
        try { return _rollback.RunEvent(_mod?.Info.Id ?? "kiln", finished: false); }
        catch (BuildException) { return null; }  // no voxel world any more; the job must still end
    }
    private bool TileWaitExpired()
    {
        // Timeout.InfiniteTimeSpan is no deadline, as for Build.Load and the edits that wait through it (since
        // 0.2.0-dev.32.18; before, StartJob refused it as a negative timeout)
        if (_transaction.Options.LoadTimeout == Timeout.InfiniteTimeSpan) return false;
        var now = Build.Elapsed;
        _loadingSince ??= now;
        return now - _loadingSince.Value >= _transaction.Options.LoadTimeout;
    }
    private void Set(BuildJobState state, string reason) => Progress = new(Total, _offset, _changed, state, reason)
        { NotUndoable = _notUndoable.Length > 0, NotUndoableReason = _notUndoable };
    private void BeginRollback(string reason)
    {
        _reason = reason;
        _transaction.Seal();
        _edit = null; // never retain/call a mod's kernel after cancellation or unload
        _rollbackRequested = true;
        // Joined water calls append their successful slices when their async scope ends. Constructing the reversal
        // earlier would capture a zero water-patch count and silently omit those writes from rollback.
        if (!_transaction.PendingWater) _rollback = Rollback();
        _loadingSince = null;
        Set(BuildJobState.RollingBack, reason);
    }
    private void Finish(bool success, bool rollbackComplete)
    {
        // Every way a job's writes end well comes here (since 0.2.0-dev.32.18): holds keep a finished edit open, and the
        // next visit asks again. A rollback's end (success false) never waits for them.
        if (success && HeldOpen()) return;
        if (_lifetime is not null) _lifetime.Retiring -= Cancel;
        var taken = TakenBack();  // before the group gets an id: a rollback reverses no history entry
        // An incomplete rollback keeps a recoverable history record, rather than losing the part that may remain.
        var id = _transaction.FinishJob(success || !rollbackComplete);
        if (!rollbackComplete) _reason += "; rollback left later changes or could not restore every write";
        _edit = null;
        Set(BuildJobState.Completed, _reason);
        if (taken is not null) Events.Post(taken);
        _completed.TrySetResult(new(success, _cancel, rollbackComplete, id, _reason)
            { NotUndoable = _notUndoable.Length > 0, NotUndoableReason = _notUndoable, CellsChanged = _changed });
    }
}

public static partial class Build
{
    private static BuildJobSettings _jobSettings = new();
    private static readonly List<BuildJob> Jobs = new();
    private static IDisposable? _jobTick;
    private static EventSubscription? _jobStop;
    private static int _jobGeneration = -1, _jobCursor;
    /// <summary>Whether sliced managed jobs can run. Underlying read/write capabilities must also be on.
    /// Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    [CapabilityGuard("build.jobs")]
    public static bool JobsAvailable { get { Rows.Ensure(); return Available; } }
    /// <summary>The shared server job budget. Since 0.2.0-dev.32.16.</summary>
    public static BuildJobSettings JobSettings => _jobSettings;
    /// <summary>Changes the server-wide slice budget and tick-rate pause threshold. Since 0.2.0-dev.32.16.</summary>
    [TickThreadOnly]
    public static void ConfigureJobs(BuildJobSettings settings)
    {
        Services.RequireTickThread("Build.ConfigureJobs");
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.CellsPerTick <= 0 || settings.CellsPerTick > 1 << 22 || !double.IsFinite(settings.MinimumTicksPerSecond) || settings.MinimumTicksPerSecond < 0
            || settings.HistoryCells < 0)
            throw new ArgumentOutOfRangeException(nameof(settings));
        _jobSettings = settings;
        Journal.TrimServer();
    }
    /// <summary>Queues a cell transform. Reads/loads each bounded slice first, then calls edit on the tick
    /// thread and compares the read cells after editing handlers. Successful jobs make one history entry; failures and
    /// cancellation roll back in budgeted slices. The callback must not itself mutate the world. No nested transaction,
    /// Journal=false, DryRun or Unloaded options, and no negative LoadTimeout other than <see cref="Timeout.InfiniteTimeSpan"/>
    /// (no deadline for its tiles, since 0.2.0-dev.32.18). Since 0.2.0-dev.32.16. Since 0.2.0-dev.32.18 slices are whole
    /// engine blocks, so the order in which edit sees cells is unspecified (each cell of the box exactly once); edit must not
    /// depend on it. Since 0.2.0-dev.32.18 a job can have its own pace (<see cref="BuildOptions.CellsPerTick"/>,
    /// <see cref="BuildOptions.MillisecondsPerTick"/>) instead of sharing the server's, and <see cref="BuildJob.Hold"/>
    /// keeps its edit open for the caller's later calls.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) starts
    /// nothing: the returned job is already completed and canceled, and calls edit for no cell. Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability("build.jobs"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static BuildJob StartJob(CellBox box, Func<CellPos, Voxel, Voxel> edit, BuildOptions? options = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.StartJob", Assembly.GetCallingAssembly(), out var mod, edit))
            return new BuildJob(box, options, null);
        Ensure("Build.StartJob");
        if (Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle)
            throw new InvalidOperationException("cannot start a build job while the server is stopping or no server world runs");
        ArgumentNullException.ThrowIfNull(edit);
        if (box.IsEmpty || box.SizeX > 4096 || box.SizeY > 4096 || box.SizeZ > 4096 ||
            (long)box.X + box.SizeX > int.MaxValue || (long)box.Y + box.SizeY > int.MaxValue || (long)box.Z + box.SizeZ > int.MaxValue)
            throw new ArgumentException("job box is empty or its coordinates overflow", nameof(box));
        var o = options ?? BuildOptions.Default;
        // a negative LoadTimeout means nothing, except Timeout.InfiniteTimeSpan: no deadline (since 0.2.0-dev.32.18)
        if (!o.Journal || o.Transaction is not null || (o.Flags & (BuildFlags.Unloaded | BuildFlags.DryRun)) != 0
            || (o.LoadTimeout < TimeSpan.Zero && o.LoadTimeout != Timeout.InfiniteTimeSpan))
            throw new ArgumentException("jobs require their own journal, loaded writes, a nonnegative timeout (or Timeout.InfiniteTimeSpan) " +
                                        "and no dry run", nameof(options));
        CheckJobPace(o);
        if (ModContext.LateCall("Build.StartJob", mod)) return new BuildJob(box, o, null);  // the retired instance
        EnsurePump();
        var job = new BuildJob(box, edit, o, mod);
        Jobs.Add(job);
        return job;
    }
    // A job's own pace (BuildOptions.CellsPerTick / MillisecondsPerTick, since 0.2.0-dev.32.18): any count from 1 and any
    // finite time above 0; no upper bound. Every call that starts a job checks it.
    internal static void CheckJobPace(BuildOptions options) =>
        EditPace.Check(options.CellsPerTick, options.MillisecondsPerTick, "a job's ");

    // The pump of queued jobs and paced undo/redo (since 0.2.0-dev.32.18), added again in each service-tick generation.
    internal static void EnsurePump()
    {
        if (_jobGeneration == ServiceTick.Generation) return;
        _jobTick?.Dispose(); _jobStop?.Dispose(); Jobs.Clear(); _jobCursor = 0; _lastTickMs = 0;
        _history = new();
        _jobGeneration = ServiceTick.Generation;
        _jobTick = ServiceTick.Add("kiln.build jobs", PumpJobs);
        // This listener belongs to the service, not the first mod that happened to queue a job.
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { _jobStop = Events.On<ServerStoppingEvent>(static _ => EndJobs(), EventPriority.Lowest); }
        finally { ModContext.CurrentMod = previous; }
    }
    private static void EndJobs()
    {
        var pending = Jobs.ToArray();
        Jobs.Clear(); _jobCursor = 0;  // the next server's first job goes first
        foreach (var job in pending) job.EndSession();
        EndHistory();
    }
    // The jobs' tick rate test, as of the last tick: the server is behind (since 1.0 a paced undo or redo asks it too).
    private static double _lastTickMs;
    private static bool TickSlow => _jobSettings.MinimumTicksPerSecond > 0 && _lastTickMs > 1000 / _jobSettings.MinimumTicksPerSecond;
    // The water steps the rollbacks of a tick have left, all jobs together: as many as one undo takes (since 1.0). Every
    // rollback gets one step a tick, also once they are used up.
    private static int _rollbackWater;
    internal static bool TakeRollbackWater() => --_rollbackWater > 0;
    private static void PumpJobs(in TickInfo tick)
    {
        _lastTickMs = tick.WallDeltaMs;
        _rollbackWater = WaterStepsPerTick;
        // Undo/redo first: each paced reversal has its own CellsPerTick a tick, beside the jobs' shared budget.
        RunHistorySteps();
        var budget = _jobSettings.CellsPerTick;
        var paused = TickSlow;
        PumpOwnPaced(paused);
        var visits = Jobs.Count;
        BuildJob? starved = null;
        while (budget > 0 && visits-- > 0 && Jobs.Count > 0)
        {
            _jobCursor %= Jobs.Count;
            var job = Jobs[_jobCursor];
            if (job.OwnPace) { _jobCursor++; continue; }  // ran above, at its own pace
            // Only the first job a tick sees the whole budget; a block bigger than it may go in parts (CellSlabs).
            var whole = budget >= _jobSettings.CellsPerTick;
            var used = job.Tick(budget, paused, split: whole);
            budget -= used;
            if (job.Completed.IsCompleted) Jobs.RemoveAt(_jobCursor);
            else
            {
                // A leftover too small for this job's next whole block: it goes first next tick, with the whole budget.
                // Otherwise a job that leaves such a leftover every tick (and so is first again every tick) starves it.
                if (used == 0 && !whole) starved ??= job;
                _jobCursor++;
            }
        }
        if (starved is null) return;
        var at = Jobs.IndexOf(starved);
        if (at >= 0) _jobCursor = at;
    }
    // Since 0.2.0-dev.32.18: each job with its own pace (BuildOptions.CellsPerTick / MillisecondsPerTick) gets all of it
    // every tick, beside the shared budget: it takes nothing from that budget, and the jobs that share it neither wait for
    // it nor slow it. Its first slice of a tick may split a block smaller than its whole pace, as the first shared job's.
    private static void PumpOwnPaced(bool paused)
    {
        BuildJob[]? paced = null;
        var n = 0;
        foreach (var job in Jobs)
            if (job.OwnPace) (paced ??= new BuildJob[Jobs.Count])[n++] = job;
        // A copy: a kernel or an editing handler may start another job meanwhile (it runs from the next tick).
        for (var i = 0; i < n; i++)
        {
            var job = paced![i];
            job.Tick(job.OwnCellsPerTick, paused, split: true);
            if (!job.Completed.IsCompleted) continue;
            var at = Jobs.IndexOf(job);
            if (at < 0) continue;
            Jobs.RemoveAt(at);
            if (at < _jobCursor) _jobCursor--;  // the shared jobs' turn stays with the same job
        }
    }
    // Test hook (Kiln.TestKit's harness, for each new harness): the shared budget goes back to the default a fresh server
    // has. It is process-wide and ConfigureJobs outlives the harness that made the call, so a test that ended with a small
    // budget would otherwise slow every undo, redo and job of the tests that run after it (an undo of 2048 cells at 2 a tick).
    internal static void ResetJobSettingsForTests() => _jobSettings = new();
}

// Walks a box in slices of whole engine blocks (since 0.2.0-dev.32.18). The native writer reads, compares, commits and
// reads back whole blocks (Build.BlockEdge cells per edge, from the native grid), so a slice of one z plane made it do
// each block once per plane. In block order: as many whole block layers (z) as the budget holds, else whole block rows
// (y) of the current layer, else a run of whole blocks (x) of the current row; a block never goes in two slices unless
// the caller allows a split (its whole budget is smaller than the block), and then its cells go in whole planes, rows or
// runs, x fastest. Each slice is a sub-box of the walked box (so within the native bounds of 4096 per axis) and at most
// the budget (at most 4 Mi cells). Shared by jobs and by history reversal (undo, redo, job rollback).
internal sealed class CellSlabs(CellBox box, int edge)
{
    private readonly long _edge = Math.Max(1, edge);
    private readonly int _endX = box.X + box.SizeX, _endY = box.Y + box.SizeY, _endZ = box.Z + box.SizeZ;
    private int _z = box.Z, _y = box.Y, _x = box.X;  // low corner of the current layer, its current row, the row's current block
    private long _inner;                              // cells of the current block a split has done (x fastest in the block)

    /// <summary>Cells in finished slices.</summary>
    public long Done { get; private set; }
    public bool Finished => _z >= _endZ;

    // The first block boundary above v, or end.
    private int Up(int v, int end)
    {
        var floor = v >= 0 ? v / _edge : -((-(long)v + _edge - 1) / _edge);
        return (int)Math.Min((floor + 1) * _edge, end);
    }

    private CellBox Block => new(_x, _y, _z, Up(_x, _endX) - _x, Up(_y, _endY) - _y, Up(_z, _endZ) - _z);

    /// <summary>The next slice, at most <paramref name="budget"/> cells; false when none fits without splitting a block and
    /// <paramref name="split"/> is false (or nothing is left).</summary>
    public bool TryNext(int budget, bool split, out CellBox slice)
    {
        slice = default;
        if (Finished || budget <= 0) return false;
        var block = Block;
        if (_inner > 0)
        {
            if (!split) return false;
            slice = Within(block, _inner, budget);
            return true;
        }
        long cells;
        if (_x == box.X && _y == box.Y)
        {
            // whole layers
            var plane = (long)box.SizeX * box.SizeY;
            var z = _z; cells = 0;
            for (var next = Up(z, _endZ); z < _endZ && cells + plane * (next - z) <= budget; z = next, next = Up(z, _endZ))
                cells += plane * (next - z);
            if (z > _z) { slice = new(box.X, box.Y, _z, box.SizeX, box.SizeY, z - _z); return true; }
        }
        if (_x == box.X)
        {
            // whole rows of the current layer
            var row = (long)box.SizeX * block.SizeZ;
            var y = _y; cells = 0;
            for (var next = Up(y, _endY); y < _endY && cells + row * (next - y) <= budget; y = next, next = Up(y, _endY))
                cells += row * (next - y);
            if (y > _y) { slice = new(box.X, _y, _z, box.SizeX, y - _y, block.SizeZ); return true; }
        }
        // whole blocks of the current row
        var column = (long)block.SizeY * block.SizeZ;
        var x = _x; cells = 0;
        for (var next = Up(x, _endX); x < _endX && cells + column * (next - x) <= budget; x = next, next = Up(x, _endX))
            cells += column * (next - x);
        if (x > _x) { slice = new(_x, _y, _z, x - _x, block.SizeY, block.SizeZ); return true; }
        if (!split) return false;
        slice = Within(block, 0, budget);
        return true;
    }

    /// <summary>The cells not passed yet, as boxes (a block a split has begun counts whole).</summary>
    public IEnumerable<CellBox> Remaining()
    {
        if (Finished) yield break;
        var block = Block;
        yield return new(_x, _y, _z, _endX - _x, block.SizeY, block.SizeZ);  // the rest of this row of blocks
        var y = _y + block.SizeY;
        if (y < _endY) yield return new(box.X, y, _z, box.SizeX, _endY - y, block.SizeZ);  // the rows after it
        var z = _z + block.SizeZ;
        if (z < _endZ) yield return new(box.X, box.Y, z, box.SizeX, box.SizeY, _endZ - z);  // the layers after that
    }

    /// <summary>Moves past <paramref name="slice"/>, the slice <see cref="TryNext"/> returned.</summary>
    public void Advance(CellBox slice)
    {
        Done += slice.Count;
        var block = Block;
        if (_inner > 0 || slice.Count < block.Count)
        {
            _inner += slice.Count;
            if (_inner < block.Count) return;
            _inner = 0;
            slice = block;
        }
        _x = slice.X + slice.SizeX;
        if (_x < _endX) return;
        _x = box.X; _y = slice.Y + slice.SizeY;
        if (_y < _endY) return;
        _y = box.Y; _z = slice.Z + slice.SizeZ;
    }

    // A split block: the contiguous cells (x fastest) from offset, as whole planes, else rows of one plane, else a run.
    private static CellBox Within(CellBox b, long offset, int budget)
    {
        var plane = (long)b.SizeX * b.SizeY;
        int x = (int)(offset % b.SizeX), y = (int)(offset / b.SizeX % b.SizeY), z = (int)(offset / plane);
        if (x == 0 && y == 0 && budget >= plane) return new(b.X, b.Y, b.Z + z, b.SizeX, b.SizeY, (int)Math.Min(b.SizeZ - z, budget / plane));
        if (x == 0 && budget >= b.SizeX) return new(b.X, b.Y + y, b.Z + z, b.SizeX, Math.Min(b.SizeY - y, budget / b.SizeX), 1);
        return new(b.X + x, b.Y + y, b.Z + z, Math.Min(b.SizeX - x, budget), 1, 1);
    }

    /// <summary>The cells of <paramref name="inner"/> (a box inside <paramref name="outer"/>) out of an array in
    /// <paramref name="outer"/>'s order; the array itself when the boxes are the same.</summary>
    public static T[] Cut<T>(CellBox outer, T[] cells, CellBox inner)
    {
        if (inner == outer) return cells;
        var result = new T[inner.Count];
        var k = 0;
        for (var z = 0; z < inner.SizeZ; z++)
        for (var y = 0; y < inner.SizeY; y++, k += inner.SizeX)
            Array.Copy(cells, outer.Index(inner.X - outer.X, inner.Y - outer.Y + y, inner.Z - outer.Z + z), result, k, inner.SizeX);
        return result;
    }
}
