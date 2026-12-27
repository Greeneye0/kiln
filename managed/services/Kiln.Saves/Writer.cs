// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// Kiln.Saves' background writer (since 0.2.0-dev.29.3, issue #39): every file of a save (blobs, the pending manifest, the
/// confirmation, the pending manifest's delete, pruning's reads and deletes) is written here, off the world's tick, so the
/// world's tick never waits for a disk. The tick thread only captures the mod data (serialized bundles, in memory) and
/// hands it over. Since 0.2.0-dev.30 the writer is a task on Kiln's own pool (kiln.tasks), not a thread of its own.
/// </summary>
/// <remarks>
/// <para><b>The seam.</b> This class is only where and in what order the jobs run: it starts with the first job,
/// takes jobs (<see cref="Stage"/>, <see cref="Commit"/>), waits for them with a bounded wait (<see cref="Drain"/>) and
/// gives its runner back (<see cref="Stop"/>). What a job writes is <see cref="SidecarFiles"/>'s, which never sees a
/// thread.</para>
/// <para><b>The runner (0.2.0-dev.30).</b> ONE Kiln-internal LongRunning task, owner <c>kiln.saves</c>, named
/// <c>SaveWriter</c> (<see cref="ComponentTask"/>), runs the loop over this class's queue: it is admitted with the first
/// job, takes the jobs one at a time in queue order, and returns its pool thread as soon as nothing is queued
/// (<see cref="IdleLinger"/>), so it holds no thread between saves, its pool time is snapshot encoding and file work, and the pool's
/// watchdog names it only when a write is really stuck. The next job admits a new one. One runner at a time is this class's own state (under its lock); one job
/// at a time is <see cref="_running"/>, whoever runs it. When its cancellation is asked (the process exit seals every
/// owner; a stop) the runner still writes every job already queued, each one whole, and only then returns: the token
/// never cuts a file job in half.</para>
/// <para><b>Without the pool.</b> When the host bound a pool that is off for the session (C# tasks off: a core and a
/// Kiln.Host of two builds, a core without the task table) the writer runs the same loop on a thread of its own, off the
/// tick (since 0.2.0-dev.32.37; logged once). That thread has no exit of its own to wait for it (the pool's exit seals its
/// runner and waits for it; a background thread just ends with the process), so from a shutdown save or a world close
/// (<see cref="Release"/>) until the next save's staging every job runs on the calling thread, as before: the exit never
/// cuts off the shutdown save, the world close's late files or anything after them (review 32.37). Where no host bound a
/// pool (the test kit, a lone service), at the process exit and with <c>KILN_SAVES_WRITER=inline</c> a job runs on the
/// calling thread, after everything queued before it, as before 0.2.0-dev.29.3 (logged once per reason). A runner that
/// was admitted but has not started after <see cref="StartGrace"/> (the pool's LongRunning threads all busy, the pool
/// parked at the exit) does not hold the queue: Kiln.Saves' start check (a timer) writes what is queued, in order, and the
/// next jobs take the synchronous path, which also writes what is queued before its own job, until the runner starts. A runner that never starts delays a staging by
/// at most <see cref="StartGrace"/>, well inside the world write's 6 s wait: it never strands a job.</para>
/// </remarks>
/// <remarks>
/// <para><b>Order.</b> Stagings go first, in the order they were made; confirmations (and their pruning) after them, in
/// order. A generation's pending manifest is therefore written before its confirmation, and a confirmation's delete of
/// the pending manifest comes after the confirmation is in place, as before. A hosted player's character sidecar
/// (<see cref="FileJob"/>, saves-io) goes in the same queue as the confirmations; it never holds the world write and never
/// cuts a held staging's hold short.</para>
/// <para><b>One write per save (saves-io).</b> A staging that a later staging of its save is known to follow
/// (<see cref="StageJob.Hold"/>: Store learns which a save has) waits in the queue for it at most <see cref="HoldLimit"/>
/// and is replaced by it, so a save's files are written once; the world write waits for the last one, as before. Anything
/// that waits for the writer (a drain, a reader, a stop, a synchronous job) ends the hold at once.</para>
/// <para><b>The world write.</b> The tick thread used to write generation R's pending manifest before the game's snapshot,
/// so the world file of revision R never reached the disk before it. Now the pump reports each staging it hands over
/// (a growing number, <c>stage_progress(issued, 0)</c>) and the writer the newest it has on disk
/// (<c>stage_progress(0, done)</c>); kiln.saves holds the game's world write on its Save2Thread until done reaches what was
/// issued (native/services/saves/stage_barrier.h; bounded and logged there). Without that barrier (an older kiln.saves, a
/// build without the world write's hook, the test kit's fake) nothing would hold the world write, so the tick thread runs
/// each job itself, in turn with the writer, as before 0.2.0-dev.29.3.</para>
/// <para><b>Back-pressure.</b> A staging that comes while an earlier staging of the same generation is still waiting
/// replaces it (the save request's staging and the snapshot staging one step later): only the newest is written, and
/// the world write waits for that one. Stagings of different generations are never merged: every world file needs its
/// own manifest. More than one save cannot pile up, since the world write of the first waits for its staging and the
/// game starts no snapshot while its previous world write runs. Pruning stops between two files when a staging is
/// waiting and runs again after the next confirmation.</para>
/// <para><b>Stops, reloads, exits.</b> A world load or reload and a backup read the folder only once the writer has
/// written everything, and while it writes nothing (<see cref="TryExclusive{T}"/>, at most <see cref="DrainLimit"/>: a
/// load that cannot read then is deferred, a backup fails). A world close and the shutdown save's confirmation wait for it
/// at most <see cref="DrainLimit"/> (logged). A process that ends with jobs
/// queued (a crash, kill -9, or after that wait) leaves what an end at that point always left: no torn file (each one
/// goes to a temp name and is renamed), a staging is on disk before its world file while the world write's wait holds,
/// and a confirmation not written yet means the next start loads that generation as <c>Staged</c>, with the same
/// data. At a normal exit the pool asks the runner to stop: it writes what is queued (logged) while the pool's exit waits
/// its own bound for it.</para>
/// </remarks>
internal sealed unsafe class SaveWriter
{
    /// <summary>The process's one writer (one runner at a time, started at the first save).</summary>
    internal static readonly SaveWriter Shared = new();

    // kiln-game-value: not a game value: NT THREADINFOCLASS ThreadIoPriority (22) and IO_PRIORITY_HINT (wdm.h: very low 0,
    // low 1, normal 2).
    private const int ThreadIoPriority = 22, IoPriorityVeryLow = 0;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationThread(nint thread, int infoClass, out int info, int length, out int returned);

    [System.Runtime.InteropServices.DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationThread(nint thread, int infoClass, ref int info, int length);

    /// <summary>Tests: whether the calls below are made (the real one: on Windows).</summary>
    internal static Func<bool> LowIoAvailable = OperatingSystem.IsWindows;

    /// <summary>This thread's file work goes behind everyone else's (its I/O priority very low) until
    /// <see cref="EndLowIo"/>, for pruning (0.2.0-dev.32.37). Only the I/O priority: its CPU and memory priority stay as
    /// they are. Review 32.37: Windows' background mode (SetThreadPriority THREAD_MODE_BACKGROUND_BEGIN) lowers those too,
    /// and its documentation warns of priority inversions for a thread that shares heaps and locks with others; a managed
    /// thread always shares the GC heap and must reach a safe point when the tick thread's allocation collects, which a
    /// low-priority thread on a busy 4-thread CPU (HTR's) may not do for seconds. Returns the priority to restore, or -1
    /// when nothing was changed (not Windows, the call refused (Wine), or already that low): then nothing is to be ended.
    /// Runs on a pool thread: always end it before the thread goes back.</summary>
    internal static int BeginLowIo()
    {
        if (!LowIoAvailable()) return -1;
        try
        {
            var thread = GetCurrentThread();
            if (NtQueryInformationThread(thread, ThreadIoPriority, out var before, sizeof(int), out _) != 0) return -1;
            if (before <= IoPriorityVeryLow) return -1;
            var low = IoPriorityVeryLow;
            return NtSetInformationThread(thread, ThreadIoPriority, ref low, sizeof(int)) == 0 ? before : -1;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return -1;
        }
    }

    /// <summary>Restores the I/O priority <see cref="BeginLowIo"/> returned (nothing for -1).</summary>
    internal static void EndLowIo(int before)
    {
        if (before < 0) return;
        try
        {
            NtSetInformationThread(GetCurrentThread(), ThreadIoPriority, ref before, sizeof(int));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    /// <summary>How long a world load, a world close, the shutdown save or a backup waits for the writer.</summary>
    internal static TimeSpan DrainLimit = TimeSpan.FromSeconds(10);

    /// <summary>How long an idle runner waits for the next job before it gives its pool thread back (0: none, it returns as
    /// soon as nothing is queued, so its pool segment's time is its file work and nothing else: tick-stats' wall time and
    /// the watchdog see writes, never waiting; review 1).</summary>
    internal static TimeSpan IdleLinger = TimeSpan.Zero;

    /// <summary>How long jobs may wait for a runner that was admitted but has not started: then Kiln.Saves' start check
    /// writes what is queued (in order, off the tick) and the next jobs are written on the calling thread until it starts.
    /// Well inside the world write's shortest wait (6 s, stage_barrier.h), so a runner that does not start never lets a
    /// world file reach the disk before its manifest (review 1).</summary>
    internal static TimeSpan StartGrace = TimeSpan.FromSeconds(1);

    /// <summary>How long a staging that a later staging of its save is expected to replace (<see cref="StageJob.Hold"/>)
    /// waits for it before it is written anyway (saves-io): the save request's staging, then the snapshot staging, then
    /// kiln.items.storage's captures-done staging come within milliseconds of each other, and only the last one is the
    /// save's. Well inside the world write's shortest wait (6 s, stage_barrier.h), like <see cref="StartGrace"/>.</summary>
    internal static TimeSpan HoldLimit = TimeSpan.FromSeconds(1);

    /// <summary>The runner's poll of a cancellation the pool asked on its own (the process exit seals every owner) while it
    /// waits for jobs: the pool's exit waits 500 ms for running bodies.</summary>
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    /// <summary>The own thread's wait between jobs (<see cref="StartOwnThread"/>): a job, a stop and a release pulse it.</summary>
    private static readonly TimeSpan OwnThreadIdleWait = TimeSpan.FromSeconds(1);

    /// <summary>The runner's owner and name on Kiln's pool (kiln.log, tick-stats, crash reports: <c>kiln.saves/SaveWriter</c>).</summary>
    internal const string Component = "kiln.saves", TaskName = "SaveWriter";

    /// <summary><c>KILN_SAVES_WRITER=inline</c>: every job on the calling thread, the pool unused (labs, diagnosis).</summary>
    internal static bool ForceInline = string.Equals(Environment.GetEnvironmentVariable("KILN_SAVES_WRITER"), "inline", StringComparison.OrdinalIgnoreCase);

    private readonly object _lock = new();
    private readonly List<StageJob> _stages = [];
    private readonly Queue<Job> _others = new();
    private Job? _running;
    private ulong _issued, _done;  // under _lock
    private volatile int _stagesWaiting;
    private int _hurry;  // under _lock: a drain, a reader or a stop waits: held stagings go now

    // the runner, under _lock
    private int _runnerGen;        // one per admission
    private bool _admitted;        // a runner was admitted and has not given up (it may not have started yet)
    private bool _inLoop;          // ... and it is in its loop, taking jobs
    private long _admittedAt;      // Stopwatch timestamp of the admission
    private KilnTask? _runner;     // the admitted runner's task
    private bool _graceLogged;     // the "has not started" line of this admission
    private Timer? _startCheck;    // armed at each admission until the runner is in its loop (StartCheck)
    private bool _stopping;        // Stop / the shutdown save: the runner returns as soon as nothing is queued
    private bool _exitWindow;      // a shutdown save or a world close until the next save's staging (StartOwnThread's limit)
    private readonly HashSet<string> _fallbacks = new(StringComparer.Ordinal);  // reasons already logged (once each)

    private readonly SidecarFiles _files;

    public SaveWriter() => _files = new SidecarFiles(() => _stagesWaiting > 0);

    internal abstract class Job
    {
        public required int Epoch;
        public required string Root;
        public required string? WorldId;
        public long Queued;
        public double TickMs;
        /// <summary>Run on the calling (tick) thread: kiln.saves has no stage barrier here, or Kiln's task pool cannot run
        /// the writer (<see cref="InlineWhy"/>), so the tick thread writes its files itself, as before 0.2.0-dev.29.3.</summary>
        public bool Inline;
        /// <summary>Why a job of a build with the stage barrier ran on the calling thread; null: no barrier.</summary>
        public string? InlineWhy;
        /// <summary>Who wrote a queued job when the writer's pool task did not (the start check): the log line's label.</summary>
        public string? Helper;

        /// <summary>A log line's account of the threads, up to the file part's label ("writer": the writer's pool task;
        /// "files": the tick thread wrote them), and the whole time.</summary>
        public (string Tick, double Total) TickPart(double queued, double work)
        {
            var total = TickMs + queued + work;
            return Inline
                ? ($"tick thread {total:F1} ms, all of it ({InlineWhy ?? "this kiln.saves does not hold the world write"}, so the tick " +
                   $"thread writes the files itself, as before 0.2.0-dev.29.3; {queued:F1} ms waiting for the writer); files", total)
                : ($"tick thread {TickMs:F1} ms; {queued:F1} ms queued; {Helper ?? "writer"}", total);
        }
    }

    /// <summary>A staging: serialized bundles and private instance snapshots captured by the tick thread.</summary>
    internal sealed class StageJob : Job
    {
        public required uint Gen;
        public required SaveReason Reason;
        public required bool Late, Snapshot;
        public required List<(string Scope, byte[] Data)> Bundles;
        /// <summary>Encodes tick-captured instance records on this job's writer, before any blob or manifest is built.
        /// No live game/mod references; consumed once, with the same generation, epoch and staging ticket.</summary>
        public Func<List<(string Scope, byte[] Data)>>? PrepareBundles;
        public required long CreatedUnixMs;
        public required string Kiln;
        public int Replaced;  // earlier stagings of its generation it replaced before they were written
        /// <summary>A later staging of this save is expected to replace it (WorldStore.Followers): the writer does not start
        /// it before <see cref="HoldUntil"/> unless something waits behind it (saves-io: one write per save).</summary>
        public bool Hold;
        public long HoldUntil;  // Stopwatch timestamp; 0: no hold
        public bool Held;       // it waited for a later staging that did not come (the log line says so)
        public ulong Ticket;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Barrier;
        // the writer's
        public JsonObject? Manifest;
        public string? Content, Key;
        public bool Written;
        public Action<bool>? Finished;
        public OwnedRecordStore.Batch? OwnedRecords;
        public string? Head, DiskText;  // the log line's parts (null: the write failed and was logged)
        public double QueuedMs, WorkMs;

        public (LogLevel Level, string Text) Line()
        {
            var (tick, total) = TickPart(QueuedMs, WorkMs);
            return (Late ? LogLevel.Warn : WorldStore.TimingLevel(total), $"{Head} in {total:F1} ms ({tick} {WorkMs:F1} ms: {DiskText})");
        }
    }

    /// <summary>A confirmation after the world write, with the store's pruning on the 3rd, 13th, 23rd... of a process
    /// (<see cref="WorldStore.PruneFirst"/>), and on the 1st when the manifests are crowded (<see cref="PruneIfCrowded"/>).</summary>
    internal sealed class CommitJob : Job
    {
        public required uint Rev, Unix;
        public required SaveReason Reason;
        public required bool Prune;
        /// <summary>The process's first confirmation while the first pruning waits for a later one: it prunes after all when
        /// the folder keeps more manifests than <see cref="WorldStore.CrowdedManifests"/> (sessions that ended before their
        /// first pruning, again and again, never let the folder grow without bound). Its look is one folder listing.</summary>
        public bool PruneIfCrowded;
        public string? WorldFile;  // when the event had no file time: its header is read here
        public OwnedRecordStore.Batch? OwnedRecords;
        public uint OwnedWorldUnix;
        public bool Hosted;
        public string? SaveDir;    // pruning keeps the generations of the world files in it (and its backup/)
    }

    /// <summary>A file of Kiln's own that is not part of a world's save (a hosted player's character sidecar, saves-io):
    /// <see cref="Work"/> writes it. It never holds the world write (no ticket) and never breaks a staging's hold; it goes
    /// after the stagings and confirmations queued before it is taken.</summary>
    internal sealed class FileJob : Job
    {
        public required string What;
        public required Func<DiskTime> Work;  // what it spent on the disk
    }

    /// <summary>The tick thread hands a file of its own over (<see cref="FileJob"/>): written by the runner, or, where none
    /// can run, on the calling thread after what is queued, as the save's own jobs.</summary>
    public void Background(FileJob job)
    {
        string? inline;
        (LogLevel, string)? note;
        lock (_lock)
        {
            inline = EnsureRunner(out note);
            if (inline == null) Enqueue(job);
        }
        if (note is var (level, text)) SavesRuntime.Log(level, text);
        if (inline != null)
        {
            job.InlineWhy = inline;
            RunInline(job);
        }
    }

    /// <summary>The tick thread hands a staging over. With kiln.saves' stage barrier and a runner on the pool it returns
    /// at once (the game's world write waits for it instead); without the barrier, or without a runner, the tick thread
    /// writes it itself, in turn with the writer, as before.</summary>
    public void Stage(StageJob job)
    {
        job.Barrier = SavesNative.StageBarrier;
        if (job.Barrier == null)
        {
            RunInline(job);
            return;
        }
        string? inline;
        (LogLevel, string)? note;
        lock (_lock)
        {
            // a shutdown save opens the exit's window; the next save's own staging ends a world close's (a late one, staged at
            // its confirmation, may be the closed world's: it leaves the window as it is)
            _exitWindow = job.Reason == SaveReason.Shutdown || (job.Late && _exitWindow);
            job.Ticket = NextTicket();
            for (var i = _stages.Count - 1; i >= 0; i--)
                if (_stages[i].Epoch == job.Epoch && _stages[i].Gen == job.Gen && _stages[i].Root == job.Root)
                {
                    job.Replaced += 1 + _stages[i].Replaced;
                    _stages.RemoveAt(i);
                }
            if (job.Hold) job.HoldUntil = Stopwatch.GetTimestamp() + (long)(HoldLimit.TotalSeconds * Stopwatch.Frequency);
            _stagesWaiting = _stages.Count;
            inline = EnsureRunner(out note);
            if (inline == null) Enqueue(job);
        }
        if (note is var (level, text)) SavesRuntime.Log(level, text);
        job.Barrier(job.Ticket, 0);  // before the pump returns: the world write of this save waits for it
        if (inline != null)
        {
            job.InlineWhy = inline;
            RunInline(job);
        }
    }

    /// <summary>The tick thread hands a confirmation over: written off the tick thread where kiln.saves has its stage
    /// barrier (every build whose world write is hooked, which is where confirmations come from) and a runner can run.</summary>
    public void Commit(CommitJob job)
    {
        if (SavesNative.StageBarrier == null)
        {
            RunInline(job);
            return;
        }
        string? inline;
        (LogLevel, string)? note;
        lock (_lock)
        {
            if (job.Reason == SaveReason.Shutdown) _exitWindow = true;
            inline = EnsureRunner(out note);
            if (inline == null) Enqueue(job);
        }
        if (note is var (level, text)) SavesRuntime.Log(level, text);
        if (inline != null)
        {
            job.InlineWhy = inline;
            RunInline(job);
        }
    }

    /// <summary>Under <see cref="_lock"/>: makes sure a runner will take the next queued job, admitting one if none is.
    /// Null when one will; else why the job runs on the calling thread (and <paramref name="note"/>: a line to log, once
    /// per reason, after the lock).</summary>
    private string? EnsureRunner(out (LogLevel, string)? note)
    {
        note = null;
        if (ForceInline) return Fallback("KILN_SAVES_WRITER=inline", LogLevel.Info, out note);
        // the pool is off and the game is exiting or the world closing: no own thread (nothing would wait for it at the exit)
        if (_exitWindow && TaskBackend.Current?.UnavailableReason is { } poolOff)
        {
            const string exit = "the shutdown save or a world close while Kiln's task pool is off";
            if (_fallbacks.Count < 16 && _fallbacks.Add(exit))
                note = (LogLevel.Info, $"Kiln.Saves: {exit} ({poolOff}): until the next save, a save's files are written on the calling " +
                                       "thread, so the process exit never cuts one off (logged once)");
            return $"Kiln's task pool is off ({poolOff}) and the writer's own thread would not outlive the process exit";
        }
        if (_admitted)
        {
            if (_runner is { IsTerminal: true })
            {
                // it ended without giving its admission back (cancelled while still queued: a seal at the exit; or the pool
                // ended it outside managed code): the next one is admitted below (review 7: checked before _inLoop)
                _admitted = false;
                _inLoop = false;
                _runner = null;
                DisarmStartCheck();
            }
            else if (_inLoop || Stopwatch.GetElapsedTime(_admittedAt) < StartGrace)
            {
                return null;  // in its loop, or just admitted: its start check writes the queue if it does not start
            }
            else
            {
                return "the writer's pool task has not started yet";
            }
        }
        try
        {
            var gen = ++_runnerGen;
            var task = ComponentTask.Create(Component, TaskName, ctx => RunnerBody(() => ctx.CancellationAsked, gen, ownThread: false)).Start();
            _admitted = true;
            _inLoop = false;
            _admittedAt = Stopwatch.GetTimestamp();
            _runner = task;
            _graceLogged = false;
            DisarmStartCheck();
            ArmStartCheck(gen);
            return null;
        }
        catch (Exception e)
        {
            // KilnUnavailableException (no pool here, the exit's SHUTDOWN, CAPABILITY), a sealed or full owner, or anything
            // else: the job is never lost for it, it is written on the calling thread
            var exiting = e is KilnUnavailableException && e.Message == "the game is exiting";
            // 0.2.0-dev.32.37 (the owner's hosted world, a core and a Kiln.Host of two builds): a host is bound and says its
            // pool is off (C# tasks off for the whole session). Every autosave then held the tick 0.3 to 3.7 s for its files
            // on a busy disk. The writer runs on a thread of its own instead, as 0.2.0-dev.29.3 did, off the tick.
            if (e is KilnUnavailableException && !exiting && TaskBackend.Current?.UnavailableReason is { } off)
            {
                if (StartOwnThread(off, out note, out var noThread)) return null;
                return Fallback($"{e.Message}; and no thread of its own could be made ({noThread})", LogLevel.Warn, out note);
            }
            return Fallback(e is KilnUnavailableException ? e.Message : $"{e.GetType().Name}: {e.Message}", exiting ? LogLevel.Info : LogLevel.Warn, out note);
        }
    }

    /// <summary>The thread's name while Kiln's task pool is off (<see cref="StartOwnThread"/>).</summary>
    internal const string OwnThreadName = "Kiln.Saves writer";

    /// <summary>Under <see cref="_lock"/>: Kiln's task pool is off in this process (<paramref name="why"/>), so the writer runs on
    /// a background thread of its own, the runner's loop as on the pool: the same queue, one job at a time, the same order,
    /// each file to a temp name and renamed. It stays (no thread is made per save: a thread's start is a call the tick would
    /// wait for) until <see cref="Stop"/> or <see cref="Release"/>; the next save makes it again. Logged once per reason.
    /// False when no thread could be made (<paramref name="failed"/>; the job is written on the calling thread).</summary>
    private bool StartOwnThread(string why, out (LogLevel, string)? note, out string? failed)
    {
        note = null;
        failed = null;
        var gen = ++_runnerGen;
        try
        {
            // a save a mod's call started can make it: the thread stays (Kiln's, for every mod), so not with that mod's flow
            var thread = new Thread(() => RunnerBody(static () => false, gen, ownThread: true)) { IsBackground = true, Name = OwnThreadName };
            ModAttribution.WithoutModFlow(thread.Start);
        }
        catch (Exception e) when (e is OutOfMemoryException or ThreadStartException)
        {
            failed = $"{e.GetType().Name}: {e.Message}";
            return false;
        }
        _admitted = true;
        _inLoop = false;
        _admittedAt = Stopwatch.GetTimestamp();
        _runner = null;
        _graceLogged = false;
        DisarmStartCheck();
        ArmStartCheck(gen);
        if (_fallbacks.Count < 16 && _fallbacks.Add("own thread: " + why))
            note = (LogLevel.Warn, $"Kiln.Saves: Kiln's task pool is off here ({why}); the writer runs on a thread of its own instead, " +
                                   "off the tick, as before 0.2.0-dev.30 (logged once)");
        return true;
    }

    private string Fallback(string why, LogLevel level, out (LogLevel, string)? note)
    {
        note = _fallbacks.Count < 16 && _fallbacks.Add(why)
            ? (level, $"Kiln.Saves: the writer cannot run on Kiln's task pool here ({why}); a save's files are written on the calling thread, " +
                      "as before 0.2.0-dev.29.3 (logged once)")
            : null;
        return $"Kiln's task pool cannot run the writer: {why}";
    }

    // The start check re-arms itself every 250 ms until the runner is in its loop and meanwhile writes every mod's queued jobs.
    // The save that arms it can be a mod's call: the timer is Kiln's, so it starts without that mod's flow (a mod that unloads
    // meanwhile must not make the writes read as its late calls).
    private void ArmStartCheck(int gen) =>
        _startCheck = ModAttribution.WithoutModFlow(() =>
            new Timer(static s => ((SaveWriter)((object[])s!)[0]).StartCheck((int)((object[])s!)[1]), new object[] { this, gen },
                      StartGrace, Timeout.InfiniteTimeSpan));

    private void DisarmStartCheck()
    {
        _startCheck?.Dispose();
        _startCheck = null;
    }

    /// <summary>The start check of admission <paramref name="gen"/> (a timer thread, <see cref="StartGrace"/> after the
    /// admission, then every 250 ms while it has still not started): while that runner is not in its loop, it writes
    /// what is queued, in order, under the same one-job-at-a-time rule, so the world write's wait sees its staging on disk
    /// and nothing waits for a runner the pool does not start (every LongRunning thread busy, the pool parked at the exit).
    /// Logged once per admission.</summary>
    private void StartCheck(int gen)
    {
        string? note = null;
        var again = false;
        while (true)
        {
            Job? help = null;
            lock (_lock)
            {
                if (gen != _runnerGen || !_admitted || _inLoop) break;  // started, or given up: nothing to do
                again = true;
                if (!_graceLogged)
                {
                    _graceLogged = true;
                    note = $"Kiln.Saves: the writer's task ({Component}/{TaskName}) has not started {Stopwatch.GetElapsedTime(_admittedAt).TotalSeconds:F1} s " +
                           "after it was admitted (Kiln's LongRunning task threads may all be busy); until it starts, Kiln.Saves writes what is queued " +
                           "itself and a save's files are written on the calling thread";
                }
                if (_running == null) help = TakeNext(release: true);
            }
            if (note != null)
            {
                SavesRuntime.Log(LogLevel.Warn, note);
                note = null;
            }
            if (help == null) break;
            help.Helper = "start check (the writer's pool task had not started)";
            Execute(help);
            Finish(help);
        }
        if (!again) return;
        lock (_lock)
            if (gen == _runnerGen && _admitted && !_inLoop) _startCheck?.Change(TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Runs a job on the calling thread, after everything handed to the writer before it. While no runner is in
    /// its loop this thread writes the queued jobs first, in order. It waits at most <see cref="DrainLimit"/> for a job
    /// that runs elsewhere (a disk that does not answer) while a runner exists to take it; then it queues the job behind it
    /// instead (logged).</summary>
    private void RunInline(Job job)
    {
        job.Inline = true;
        job.Queued = Stopwatch.GetTimestamp();
        var sw = Stopwatch.StartNew();
        var hurried = false;
        try
        {
            RunInlineAfterQueue(job, sw, ref hurried);
        }
        finally
        {
            if (hurried)
                lock (_lock)
                    _hurry--;
        }
    }

    private void RunInlineAfterQueue(Job job, Stopwatch sw, ref bool hurried)
    {
        while (true)
        {
            Job? help = null;
            string? queuedBehind = null;
            (LogLevel, string)? note = null;
            lock (_lock)
            {
                if (job is StageJob { Ticket: 0 } s) s.Ticket = NextTicket();
                while (true)
                {
                    if (_running == null)
                    {
                        if (!_inLoop && TakeNext(release: true) is { } next)
                        {
                            help = next;
                            break;
                        }
                        if (_stages.Count == 0 && _others.Count == 0)
                        {
                            _running = job;
                            break;
                        }
                    }
                    if (!hurried)
                    {
                        hurried = true;  // the runner writes a held staging now: this job waits behind it
                        _hurry++;
                        Monitor.PulseAll(_lock);
                    }
                    if (sw.Elapsed >= DrainLimit && _admitted)
                    {
                        // a job that runs elsewhere does not end (a disk that does not answer) and a runner exists to take
                        // this one after it: it waits in the queue (without a runner the wait stays unbounded, as before)
                        job.Inline = false;
                        queuedBehind = $"Kiln.Saves: {(job is FileJob f ? f.What : job is StageJob ? "a save's staging" : "a save's confirmation")} waited {sw.Elapsed.TotalSeconds:F0} s " +
                                       "for the writer's job before it (the disk does not answer); it is queued behind it";
                        Enqueue(job);
                        EnsureRunner(out note);
                        break;
                    }
                    Monitor.Wait(_lock, Poll);
                }
            }
            if (queuedBehind != null)
            {
                SavesRuntime.Log(LogLevel.Warn, queuedBehind);
                if (note is var (level, text)) SavesRuntime.Log(level, text);
                return;
            }
            if (help == null) break;
            help.Inline = true;
            help.InlineWhy = job.InlineWhy;
            Execute(help);
            Finish(help);
        }
        Execute(job);
        Finish(job);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? (a > TimeSpan.Zero ? a : TimeSpan.Zero) : b;

    /// <summary>Under <see cref="_lock"/>, with nothing running: the next queued job, now <see cref="_running"/>. Null also
    /// while the only queued job is a staging held for a later staging of its save (<see cref="StageJob.Hold"/>), unless
    /// <paramref name="release"/> or someone waits for the writer.</summary>
    private Job? TakeNext(bool release = false)
    {
        Job job;
        // an earlier world's confirmation (its world closed while the disk was slow, past the drain's wait) goes before the
        // next world's staging: SidecarFiles keeps one world session's memory, and meeting the older world after the newer
        // one's staging would forget what it kept of the new one (a failed staging its confirmation writes late). What was
        // queued before that confirmation goes before it, as always
        if (_stages.Count > 0 && ConfirmsEarlierWorld(_stages[0].Epoch))
        {
            _running = _others.Dequeue();
            return _running;
        }
        if (_stages.Count > 0)
        {
            var first = _stages[0];
            if (first.HoldUntil != 0)
            {
                if (!release && _hurry == 0 && _stages.Count == 1 && !SaveJobsQueued() && Stopwatch.GetTimestamp() < first.HoldUntil)
                    return null;  // a file job waits with it: the staging goes first when it goes
                first.Held = Stopwatch.GetTimestamp() >= first.HoldUntil;
                first.HoldUntil = 0;
            }
            job = _stages[0];
            _stages.RemoveAt(0);
            _stagesWaiting = _stages.Count;
        }
        else if (_others.Count > 0)
        {
            job = _others.Dequeue();
        }
        else
        {
            return null;
        }
        _running = job;
        return job;
    }

    /// <summary>Under <see cref="_lock"/>: a confirmation of a world before that one is queued, wherever it stands.</summary>
    private bool ConfirmsEarlierWorld(int epoch)
    {
        foreach (var j in _others)
            if (j is CommitJob && j.Epoch < epoch)
                return true;
        return false;
    }

    /// <summary>Under <see cref="_lock"/>: a confirmation is queued (a <see cref="FileJob"/> does not count).</summary>
    private bool SaveJobsQueued()
    {
        foreach (var j in _others)
            if (j is not FileJob)
                return true;
        return false;
    }

    /// <summary>Staging numbers grow by one and skip 0 (stage_progress's "unchanged") when they wrap; they are compared as
    /// serial numbers (<see cref="Later"/>, stage_barrier.h), so the wrap after 2^64 stagings changes nothing.</summary>
    private ulong NextTicket()
    {
        if (++_issued == 0) _issued = 1;
        return _issued;
    }

    internal static bool Later(ulong a, ulong b) => (long)(a - b) > 0;

    /// <summary>Under <see cref="_lock"/>: how long the runner may sleep before the held staging's hold ends.</summary>
    private TimeSpan HoldLeft()
    {
        if (_stages.Count == 0 || _stages[0].HoldUntil == 0) return Poll;
        var left = TimeSpan.FromSeconds((_stages[0].HoldUntil - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
        return left <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : Min(left, Poll);
    }

    private void Enqueue(Job job)
    {
        job.Queued = Stopwatch.GetTimestamp();
        _stopping = false;
        if (job is StageJob s)
        {
            _stages.Add(s);
            _stagesWaiting = _stages.Count;
        }
        else
        {
            _others.Enqueue(job);
        }
        Monitor.PulseAll(_lock);
    }

    /// <summary>Nothing queued and nothing running.</summary>
    public bool Idle
    {
        get
        {
            lock (_lock) return _running == null && _stages.Count == 0 && _others.Count == 0;
        }
    }

    /// <summary>Tests: someone waits for the writer now (a drain, a reader, a stop or a synchronous job), so a test that
    /// holds the writer can let it go once the waiting it checks has begun.</summary>
    internal bool Awaited
    {
        get
        {
            lock (_lock) return _hurry > 0;
        }
    }

    /// <summary>Waits until the writer has written everything handed to it, at most <paramref name="limit"/> (default
    /// <see cref="DrainLimit"/>); logs a wait over 250 ms, and one that ran out. Returns whether it is idle.</summary>
    public bool Drain(string why, TimeSpan? limit = null)
    {
        var max = limit ?? DrainLimit;
        var sw = Stopwatch.StartNew();
        bool idle;
        int left;
        lock (_lock)
        {
            _hurry++;  // a held staging goes now: nothing replaces it while this waits
            Monitor.PulseAll(_lock);
            try
            {
                while (!(idle = _running == null && _stages.Count == 0 && _others.Count == 0) && sw.Elapsed < max)
                    Monitor.Wait(_lock, Min(max - sw.Elapsed, Poll));
            }
            finally
            {
                _hurry--;
            }
            left = _stages.Count + _others.Count + (_running != null ? 1 : 0);
        }
        var ms = sw.Elapsed.TotalMilliseconds;
        if (!idle)
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: {why}: the writer still has {left} write(s) to do after {ms:F0} ms; they go on in the " +
                                            "background (a crash before they are done loads an older generation, or this one as staged)");
        else if (ms > WorldStore.SlowMs)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: {why}: waited {ms:F1} ms for the writer to finish its files");
        return idle;
    }

    /// <summary>Runs <paramref name="read"/> on the calling thread once the writer has written everything handed to it, and
    /// with nothing written while it runs, so a load or a backup reads the sidecar folder as one state (review 1: a reader
    /// that went on while a confirmation was being written could list a pending manifest, see it replaced by its
    /// confirmation and deleted, and take an older generation). Waits at most <paramref name="limit"/> (review 2: a disk
    /// that never answers must not hold the tick thread for good); false when the writer was still busy then, and
    /// <paramref name="read"/> did not run: the caller defers (a load) or fails (a backup). <paramref name="read"/> must not
    /// hand the writer a job (it would wait for itself).</summary>
    public bool TryExclusive<T>(string why, TimeSpan limit, Func<T> read, out T result)
    {
        var sw = Stopwatch.StartNew();
        int left;
        lock (_lock)
        {
            _hurry++;
            Monitor.PulseAll(_lock);
            try
            {
                while ((left = _stages.Count + _others.Count + (_running != null ? 1 : 0)) > 0 && sw.Elapsed < limit)
                    Monitor.Wait(_lock, Min(limit - sw.Elapsed, Poll));
            }
            finally
            {
                _hurry--;
            }
            if (left == 0) _running = Reader;
        }
        var ms = sw.Elapsed.TotalMilliseconds;
        if (left > 0)
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: {why}: the writer still has {left} write(s) to do after {ms:F0} ms (the disk does " +
                                            "not answer); not read now");
            result = default!;
            return false;
        }
        if (ms > WorldStore.SlowMs) SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: {why}: waited {ms:F1} ms for the writer to finish its files");
        try
        {
            result = read();
            return true;
        }
        finally
        {
            lock (_lock)
            {
                _running = null;
                Monitor.PulseAll(_lock);
            }
        }
    }

    /// <summary>Generation <paramref name="gen"/> of the folder <paramref name="root"/>: its newest staging, or its staging
    /// written again at the confirmation, could not be written (its tries failed). Read while the writer is idle
    /// (<see cref="TryExclusive{T}"/>).</summary>
    public bool WriteFailed(string root, uint gen) => _files.Failed(root, gen);

    public string? LatestBundles(int session, uint gen) => _files.LatestBundles(session, gen);

    private sealed class ReaderJob : Job;

    /// <summary>What <see cref="_running"/> holds while <see cref="TryExclusive{T}"/> reads.</summary>
    private static readonly ReaderJob Reader = new() { Epoch = 0, Root = "", WorldId = null };

    /// <summary>Drains (bounded, as <see cref="Drain"/>) and lets the runner give its pool thread back now instead of after
    /// <see cref="IdleLinger"/>; the next job admits one again. Returns whether everything was written and no runner is
    /// admitted any more (one admitted but not started yet returns as soon as it starts) within <paramref name="limit"/>.</summary>
    public bool Stop(string why, TimeSpan? limit = null)
    {
        var max = limit ?? DrainLimit;
        var sw = Stopwatch.StartNew();
        var drained = Drain(why, max);
        if (!drained) return false;
        lock (_lock)
        {
            if (!_admitted) return true;
            _stopping = true;
            Monitor.PulseAll(_lock);
            while (_admitted && _stopping && sw.Elapsed < max) Monitor.Wait(_lock, Min(max - sw.Elapsed, Poll));
            return !_admitted;
        }
    }

    /// <summary>Lets the runner give its pool thread back as soon as nothing is queued, without waiting for it (any
    /// thread): the shutdown save and a world close, after their drain. While Kiln's task pool is off, the jobs until the
    /// next save's staging run on the calling thread (<see cref="_exitWindow"/>).</summary>
    public void Release()
    {
        lock (_lock)
        {
            _exitWindow = true;
            if (!_admitted) return;
            _stopping = true;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Tests: the fallback lines are logged once per process; a test that checks one starts from none.</summary>
    internal void ForgetLoggedFallbacks()
    {
        lock (_lock) _fallbacks.Clear();
    }

    /// <summary>A runner is admitted now: on the pool, or the writer's own thread while the pool is off (tests).</summary>
    internal bool Started
    {
        get
        {
            lock (_lock) return _admitted;
        }
    }

    /// <summary>The admitted runner's task, while there is one (tests, diagnostics).</summary>
    internal KilnTask? Runner
    {
        get
        {
            lock (_lock) return _admitted ? _runner : null;
        }
    }

    // ---- the runner (a pool task, or the writer's own thread while the pool is off) ----

    /// <param name="cancellationAsked">The pool's own cancellation (the exit seals every owner); never for the own thread.</param>
    /// <param name="gen">The admission it runs for.</param>
    /// <param name="ownThread">The writer's own thread (<see cref="StartOwnThread"/>): it waits for the next job instead of
    /// returning when nothing is queued.</param>
    private void RunnerBody(Func<bool> cancellationAsked, int gen, bool ownThread)
    {
        var mine = false;
        long cancelledAt = 0, idleSince = 0;
        int leftAtCancel = 0, written = 0;
        try
        {
            lock (_lock)
            {
                if (gen != _runnerGen || !_admitted) return;  // an older admission that was given up (it never ran)
                mine = true;
                _inLoop = true;
                DisarmStartCheck();
                Monitor.PulseAll(_lock);
            }
            while (true)
            {
                // the pool's own cancellation (the exit's seal) reaches a running segment only through this poll; a native
                // call, made outside the lock (review 13)
                var cancelled = cancellationAsked();
                Job? job = null;
                string? notice = null;
                lock (_lock)
                {
                    if (_running == null && (_stages.Count > 0 || _others.Count > 0))
                    {
                        if (cancelled && cancelledAt == 0)
                        {
                            // the pool asked the runner to stop (the process exits): what is queued is still written, each job whole
                            cancelledAt = Stopwatch.GetTimestamp();
                            leftAtCancel = _stages.Count + _others.Count;
                            notice = $"Kiln.Saves: the writer's task was asked to stop (the game is exiting, or Kiln stopped it) with {leftAtCancel} " +
                                     "write(s) queued; it writes them before it ends";
                        }
                        job = TakeNext(release: cancelled || _stopping);
                        idleSince = 0;
                        if (job == null) Monitor.Wait(_lock, HoldLeft());  // a staging held for its save's next one
                    }
                    else if (_running == null)
                    {
                        if (idleSince == 0) idleSince = Stopwatch.GetTimestamp();
                        if (cancelled || _stopping || (!ownThread && Stopwatch.GetElapsedTime(idleSince) >= IdleLinger))
                        {
                            // nothing queued, nothing running: the pool thread goes back; the next job admits a runner again
                            _admitted = false;
                            _inLoop = false;
                            _runner = null;
                            _stopping = false;
                            mine = false;
                            Monitor.PulseAll(_lock);
                            return;
                        }
                        Monitor.Wait(_lock, ownThread ? OwnThreadIdleWait : Poll);  // a new job, a stop or a release pulses
                    }
                    else
                    {
                        Monitor.Wait(_lock, Poll);  // a reader (TryExclusive) or a synchronous job holds the folder
                    }
                }
                if (notice != null) SavesRuntime.Log(LogLevel.Info, notice);
                if (job == null) continue;
                Execute(job);
                Finish(job);
                if (cancelledAt != 0) written++;
            }
        }
        finally
        {
            if (mine)
                lock (_lock)
                {
                    // the body ended another way (a fault in this class): the next job admits a runner again
                    if (gen == _runnerGen)
                    {
                        _admitted = false;
                        _inLoop = false;
                        _runner = null;
                    }
                    Monitor.PulseAll(_lock);
                }
            if (cancelledAt != 0)
                SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: the writer's task was asked to stop with {leftAtCancel} write(s) queued; it wrote {written} " +
                                                $"before it ended, in {Stopwatch.GetElapsedTime(cancelledAt).TotalMilliseconds:F1} ms");
        }
    }

    /// <summary>One job, on whichever thread holds <see cref="_running"/>: never two at once.</summary>
    private void Execute(Job job)
    {
        try
        {
            if (job is FileJob f) RunFile(f);  // not the save folder's: SidecarFiles' world session state stays as it is
            else _files.Run(job);
        }
        catch (Exception e)
        {
            SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: the writer failed: {e}");
            SaveFailures.Failed(e);
        }
        finally
        {
            if (job is CommitJob { OwnedRecords: { } batch } commit) batch.Finish(commit.OwnedWorldUnix);
        }
    }

    private static void RunFile(FileJob job)
    {
        var queued = Stopwatch.GetElapsedTime(job.Queued).TotalMilliseconds;
        var t = Stopwatch.GetTimestamp();
        DiskTime disk;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                disk = job.Work();
                break;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < SidecarFiles.WriteAttempts)
            {
                // A transient lock must not lose the final sidecar when there is no next save.
                Thread.Sleep(SidecarFiles.RetryMs * attempt);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SavesRuntime.Log(LogLevel.Error, $"Kiln.Saves: writing {job.What} failed {attempt} times: {e.Message}; its newest contents remain " +
                                                "pending for the next save or world close (exiting before a successful retry loses this update)");
                SavesIoNative.Report(SavesIoNative.Sidecar, default, queued, Stopwatch.GetElapsedTime(t).TotalMilliseconds, job.Inline, failed: true);
                SaveFailures.Failed(e);
                return;
            }
        }
        var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        if (disk.Files > 0) SavesIoNative.Report(SavesIoNative.Sidecar, disk, queued, ms, job.Inline, failed: false);  // tick-stats "saves"
        if (ms > WorldStore.SlowMs)
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: {job.What} written in {ms:F1} ms, {queued:F1} ms after it was queued " +
                                            $"({(job.Inline ? "on the calling thread" : "off the tick thread")})");
    }

    private void Finish(Job job)
    {
        lock (_lock)
        {
            _running = null;
            if (job is StageJob s && Later(s.Ticket, _done)) _done = s.Ticket;
            Monitor.PulseAll(_lock);
        }
        if (job is not StageJob st) return;
        st.Finished?.Invoke(st.Written);
        if (st.Barrier != null) st.Barrier(0, st.Ticket);  // the world write of its save may go now
        if (st.Head != null)
        {
            var (level, text) = st.Line();
            SavesRuntime.Log(level, text);
        }
    }
}

/// <summary>What one write of the save path spent on its files, item by item, so a log line from a slow disk says where
/// the time went (issue #39: a confirmation of 4.6 s with 0.4 ms of it itemised). Every file operation goes through
/// here and through <see cref="WorldStore.IoHook"/>.</summary>
internal struct DiskTime
{
    public int Files, Unforced, Through, Checks, Reads, Deletes, Lists, Folders;
    public double CreateMs, WriteMs, FlushMs, CloseMs, RenameMs, CheckMs, ReadMs, DeleteMs, ListMs, FolderMs, CpuMs;

    /// <summary>The slowest single file operation (since 0.2.0-dev.31.5): one player's lines said "9152.5 ms renaming" for 3
    /// files and not which rename waited. Over <see cref="SlowOpMs"/> the line names it, after the items (in seconds, so the
    /// items still add up).</summary>
    public double WorstMs;
    public string? WorstWhat;

    /// <summary>A single file operation slower than this is named in the line.</summary>
    internal static double SlowOpMs = 250;

    /// <summary>The clock the file operations are timed with (tests turn it: which operation was the slowest).</summary>
    internal static Func<long> Clock = Stopwatch.GetTimestamp;

    /// <summary>One operation's time: kept when it is the slowest so far. A blob is named by the start of its hash, a
    /// manifest or a save file by its file name (never a folder).</summary>
    public void Note(string what, string path, double ms)
    {
        if (ms <= WorstMs) return;
        WorstMs = ms;
        var name = Path.GetFileName(path);
        var dot = name.IndexOf(".tmp-", StringComparison.Ordinal);
        if (dot > 0) name = name[..dot];
        WorstWhat = string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))), "blobs", StringComparison.Ordinal)
            ? $"{what} blob {Path.GetFileNameWithoutExtension(name)[..Math.Min(12, Path.GetFileNameWithoutExtension(name).Length)]}"
            : $"{what} {name}";
    }

    public readonly double Itemised =>
        CreateMs + WriteMs + FlushMs + CloseMs + RenameMs + CheckMs + ReadMs + DeleteMs + ListMs + FolderMs + CpuMs;

    private static string S(int n) => n == 1 ? "" : "s";

    /// <summary>" (1 forced to disk, 2 written through)": how the files reached the disk (saves-io).</summary>
    private readonly string Kinds()
    {
        var forced = Files - Unforced - Through;
        var parts = new List<string>(3);
        if (forced > 0 && (Unforced > 0 || Through > 0)) parts.Add($"{forced} forced to disk");
        if (Through > 0) parts.Add($"{Through} written through");
        if (Unforced > 0) parts.Add($"{Unforced} not forced to disk");
        return parts.Count == 0 ? "" : $" ({string.Join(", ", parts)})";
    }

    /// <param name="total">The whole time of the step these files belong to: what is not itemised shows as "else".</param>
    public readonly string Text(double total)
    {
        var sb = new StringBuilder();
        if (Files == 0) sb.Append("no file written");
        else
            sb.Append($"{Files} file{S(Files)} written{Kinds()}: {CreateMs:F1} ms creating, " +
                      $"{WriteMs:F1} ms writing, {FlushMs:F1} ms forcing to disk, {CloseMs:F1} ms closing, {RenameMs:F1} ms renaming");
        if (Checks > 0) sb.Append($"; {Checks} checked in {CheckMs:F1} ms");
        if (Reads > 0) sb.Append($"; {Reads} read in {ReadMs:F1} ms");
        if (Deletes > 0) sb.Append($"; {Deletes} deleted in {DeleteMs:F1} ms");
        if (Lists > 0) sb.Append($"; {Lists} folder{S(Lists)} listed in {ListMs:F1} ms");
        if (Folders > 0) sb.Append($"; {Folders} folder{S(Folders)} made in {FolderMs:F1} ms");
        sb.Append($"; {CpuMs:F1} ms hashing and JSON; {Math.Max(0, total - Itemised):F1} ms else");
        if (WorstWhat != null && WorstMs > SlowOpMs) sb.Append($"; slowest: {WorstWhat}, {WorstMs / 1000:F2} s");
        return sb.ToString();
    }

    private static long Now() => Clock();
    private static double Since(long t) => Stopwatch.GetElapsedTime(t, Clock()).TotalMilliseconds;

    public bool Exists(string path)
    {
        var t = Now();
        WorldStore.Io("check");
        var r = File.Exists(path);
        var ms = Since(t);
        CheckMs += ms;
        Checks++;
        Note("checking", path, ms);
        return r;
    }

    // Compare against the immutable staging without allocating another copy of a large bundle.
    public bool Matches(string path, ReadOnlySpan<byte> expected)
    {
        var t = Now();
        try
        {
            WorldStore.Io("read");
            using var input = File.OpenRead(path);
            if (input.Length != expected.Length) return false;
            Span<byte> buffer = stackalloc byte[8192];
            while (!expected.IsEmpty)
            {
                var part = buffer[..Math.Min(buffer.Length, expected.Length)];
                input.ReadExactly(part);
                if (!part.SequenceEqual(expected[..part.Length])) return false;
                expected = expected[part.Length..];
            }
            return true;
        }
        finally
        {
            var ms = Since(t);
            ReadMs += ms;
            Reads++;
            Note("reading", path, ms);
        }
    }

    public byte[] ReadAll(string path)
    {
        var t = Now();
        try
        {
            WorldStore.Io("read");
            return File.ReadAllBytes(path);
        }
        finally
        {
            var ms = Since(t);
            ReadMs += ms;
            Reads++;
            Note("reading", path, ms);
        }
    }

    public WorldStore.Header? ReadHeader(string file)
    {
        var t = Now();
        var h = WorldStore.ReadHeader(file);
        var ms = Since(t);
        ReadMs += ms;
        Reads++;
        Note("reading", file, ms);
        return h;
    }

    public void Delete(string path)
    {
        var t = Now();
        try
        {
            WorldStore.Io("delete");
            File.Delete(path);
        }
        finally
        {
            var ms = Since(t);
            DeleteMs += ms;
            Deletes++;
            Note("deleting", path, ms);
        }
    }

    public T List<T>(Func<T> list)
    {
        var t = Now();
        try
        {
            WorldStore.Io("list");
            return list();
        }
        finally
        {
            ListMs += Since(t);
            Lists++;
        }
    }

    public void CreateFolder(string path)
    {
        var t = Now();
        WorldStore.Io("folder");
        Directory.CreateDirectory(path);
        var ms = Since(t);
        FolderMs += ms;
        Folders++;
        Note("making the folder", path, ms);
    }
}
