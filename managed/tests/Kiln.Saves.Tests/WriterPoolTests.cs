// SPDX-License-Identifier: MIT
// Kiln.Saves' writer on Kiln's task pool (0.2.0-dev.30, "Kiln's own save writing runs on the task pool"): one
// Kiln-internal LongRunning task kiln.saves/SaveWriter instead of a thread of its own, the same jobs in the same order,
// every queued job written when the pool asks it to stop (the process exit), the synchronous path when the pool cannot
// run it (logged once), a runner that never starts never strands a job, and the pool and the synchronous path write the
// same files.
using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;
using static Kiln.InstanceHarness;

#pragma warning disable xUnit1031  // the test thread is the tick here: it blocks on the fakes as the game would

namespace Kiln;

[Collection("instance data")]
public sealed class WriterPoolTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Busy = TimeSpan.FromMinutes(2);  // a blocker's own limit, past the waits above
    private readonly InstanceHarness _h = new();
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly Func<string, ulong>? _owners = ComponentTask.Owners;
    private readonly Dictionary<string, object?> _knobs = [];
    private readonly List<ManualResetEventSlim> _gates = [];
    private readonly LogCapture _log = new();
    private readonly List<string> _copies = [];

    public WriterPoolTests()
    {
        Assert.True(Store.Writer.Stop("test start"), "the writer did not stop");  // no runner of an earlier test
        Store.Writer.ForgetLoggedFallbacks();                                     // "logged once" counts from here
        Backend.Current = _log;
        // A runner a busy machine starts late stays the runner; the tests of the start check set their own grace.
        SetKnob("StartGrace", Long);
    }

    public void Dispose()
    {
        foreach (var g in _gates) g.Set();
        WorldStore.IoHook = _hook;
        ComponentTask.Owners = _owners;
        foreach (var (name, value) in _knobs) Knob(name).SetValue(null, value);
        try
        {
            Store.Writer.Stop("test end");
        }
        finally
        {
            Backend.Current = _backend;
            _h.Dispose();
            foreach (var c in _copies)
                try
                {
                    Directory.Delete(c, recursive: true);
                }
                catch (IOException)
                {
                }
        }
    }

    // ---- helpers ----

    private static FieldInfo Knob(string name) =>
        typeof(SaveWriter).GetField(name, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(nameof(SaveWriter), name);

    private void SetKnob(string name, object value)
    {
        var f = Knob(name);
        if (!_knobs.ContainsKey(name)) _knobs[name] = f.GetValue(null);
        f.SetValue(null, value);
    }

    private string Pending(uint revision) => Path.Combine(_h.Root, "manifests", $"{revision:D10}.pending.json");
    private string Confirmed(uint revision, uint unix) => Path.Combine(_h.Root, "manifests", $"{revision:D10}-{unix}.json");

    private static void Dispatch(uint kind, ulong seq, uint revision, ulong saveSeq = 0, uint unix = 0, SaveReason reason = SaveReason.Autosave) =>
        typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new SavesNative.Event { Kind = kind, Seq = seq, Revision = revision, SaveSeq = saveSeq, WorldUnix = unix, Reason = (uint)reason }]);

    private static void Bundles(int value)
    {
        for (var i = 0; i < 5; i++)
            Store.GetBundleRaw($"world/mod-{i}", $"mod-{i}").Keys["state"] = new WorldStore.Slot { Json = $"{{\"v\":{value + i}}}" };
    }

    /// <summary>A whole save through the events, the world write waiting as kiln.saves' barrier makes it wait.</summary>
    private static void Save(uint gen, SaveReason reason = SaveReason.Autosave)
    {
        var seq = gen * 100UL;
        Dispatch(SavesNative.EvSaving, seq, gen, reason: reason);
        Dispatch(SavesNative.EvSnapshot, seq + 1, gen, saveSeq: seq, reason: reason);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Dispatch(SavesNative.EvWritten, seq + 2, gen, saveSeq: seq, unix: 1000 + gen, reason: reason);
    }

    /// <summary>The threads every file operation of the save path ran on.</summary>
    private List<(int Thread, string Op)> WatchThreads()
    {
        var seen = new List<(int, string)>();
        WorldStore.IoHook = op =>
        {
            lock (seen) seen.Add((Environment.CurrentManagedThreadId, op));
        };
        return seen;
    }

    /// <summary>The writer stops before its next file operation named <paramref name="op"/> off this thread until the
    /// returned gate is set; <paramref name="reached"/> is set when it got there.</summary>
    private ManualResetEventSlim FreezeAt(string op, out ManualResetEventSlim reached)
    {
        var gate = new ManualResetEventSlim();
        var at = new ManualResetEventSlim();
        _gates.Add(gate);
        var tick = Environment.CurrentManagedThreadId;
        var once = 0;
        WorldStore.IoHook = o =>
        {
            if (o != op || Environment.CurrentManagedThreadId == tick || Interlocked.Exchange(ref once, 1) != 0) return;
            at.Set();
            gate.Wait(Long);
        };
        reached = at;
        return gate;
    }

    private static void Until(Func<bool> condition, string what) => Assert.True(SpinWait.SpinUntil(condition, Long), what);

    /// <summary>Sets <paramref name="gate"/> once someone waits for the writer (a synchronous job, a drain, a reader), so
    /// the waiting a test checks has begun. On a thread of its own: the test's thread is the one that waits.</summary>
    private static void ReleaseWhenAwaited(ManualResetEventSlim gate) => new Thread(() =>
    {
        while (!gate.IsSet)
            if (SaveWriter.Shared.Awaited) gate.Set();
            else Thread.Sleep(1);
    }) { IsBackground = true }.Start();

    // ---- the runner ----

    [Fact]
    public void TheWriterIsOneLongRunningTaskOfKilnSavesOnKilnsPool()
    {
        using var native = new FakeSavesTable();
        var before = TestPool.WriterAdmissions();
        var threads = WatchThreads();
        Bundles(1);
        Save(1);
        Bundles(10);
        Save(2);
        Written();
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.True(TestPool.WriterAdmissions() - before >= 1, "the writer's runner was admitted on the pool");
        lock (TestPool.Pool.Admitted)
            Assert.True(TestPool.Pool.Admitted.Last(a => a.Name == SaveWriter.TaskName).Options.LongRunning);
        lock (threads)
        {
            Assert.NotEmpty(threads);
            Assert.All(threads, t => Assert.True(TestPool.Pool.IsWorker(t.Thread), $"'{t.Op}' ran on thread {t.Thread}, not on a pool worker"));
        }
        Assert.DoesNotContain(_log.Lines, l => l.Text.Contains("cannot run on Kiln's task pool"));
    }

    [Fact]
    public void JobsRunOneAtATimeInTheOrderTheyWereHandedOverWhileOtherOwnersTasksRun()
    {
        using var native = new FakeSavesTable();
        using var stop = new CancellationTokenSource();
        var others = Enumerable.Range(0, 2).Select(i => new ComponentTask(0x77000 + (ulong)i, "other", "busy", ctx =>
        {
            while (!stop.IsCancellationRequested && !ctx.Cancellation.IsCancellationRequested) Thread.SpinWait(1000);
        }).Start()).ToList();
        var inside = 0;
        var overlaps = 0;
        WorldStore.IoHook = _ =>
        {
            if (Interlocked.Increment(ref inside) > 1) Interlocked.Increment(ref overlaps);
            Thread.Sleep(1);
            Interlocked.Decrement(ref inside);
        };
        for (uint gen = 1; gen <= 6; gen++)
        {
            Bundles((int)gen * 10);
            Save(gen);
        }
        Written();
        stop.Cancel();
        foreach (var t in others) Assert.True(t.WaitEnded(Long));
        Assert.Equal(0, Volatile.Read(ref overlaps));
        Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);
        for (uint gen = 1; gen <= 6; gen++)
        {
            Assert.True(File.Exists(Confirmed(gen, 1000 + gen)), $"generation {gen} confirmed");
            Assert.False(File.Exists(Pending(gen)), $"generation {gen}'s pending manifest deleted");
        }
        List<uint> staged;
        lock (_log.Lines)
            staged = _log.Lines.Select(l => l.Text).Where(t => t.StartsWith("Kiln.Saves: staged mod data generation ", StringComparison.Ordinal))
                .Select(t => uint.Parse(t["Kiln.Saves: staged mod data generation ".Length..].Split(' ')[0])).ToList();
        Assert.Equal(staged.Order().ToList(), staged);  // written in the order they were handed over
        Assert.Equal(DataMatch.Exact, _h.Restart(6, new FakeInstanceWorld()));
    }

    [Fact]
    public void TheRunnerGivesItsThreadBackWhenNothingIsQueuedAndTheNextSaveAdmitsAnother()
    {
        using var native = new FakeSavesTable();
        var before = TestPool.WriterAdmissions();
        Bundles(1);
        Save(1);
        Written();
        Until(() => !Store.Writer.Started, "the idle runner gave its thread back");  // no waiting on the pool between saves
        var first = TestPool.WriterAdmissions();
        Assert.True(first > before);
        Bundles(2);
        Save(2);
        Written();
        Assert.True(TestPool.WriterAdmissions() > first, "the next save admitted a runner again");
        Until(() => !Store.Writer.Started, "and that one gave its thread back too");
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
        Assert.Equal(6, int.Parse(Store.FindBundle("world/mod-4")!.Keys["state"].Json!.Split(':')[1].TrimEnd('}')));
    }

    [Fact]
    public void WhenThePoolAsksTheRunnerToStopItStillWritesEveryQueuedJobAndThenEnds()
    {
        const ulong exiting = 0xE817;  // an owner of its own: the test seals it as the process exit seals every owner
        ComponentTask.Owners = c => c == SaveWriter.Component ? exiting : 0;
        using var native = new FakeSavesTable();
        Bundles(1);
        Save(1);
        Written();
        Bundles(20);
        var gate = FreezeAt("rename", out var reached);    // the runner is in the middle of the save request's staging
        Dispatch(SavesNative.EvSaving, 200, 2);
        Assert.True(reached.Wait(Long), "the runner never got there");
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);            // the snapshot staging waits in the queue
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);  // and the confirmation behind it
        var runner = Store.Writer.Runner;
        Assert.NotNull(runner);
        TestPool.Pool.SealOwner(exiting);                  // the exit: every owner sealed, running bodies signalled
        gate.Set();
        Assert.True(runner!.WaitEnded(Long), "the runner did not end after its queue");
        Assert.Equal(KilnTaskState.Completed, runner.State);
        Assert.True(File.Exists(Confirmed(2, 1002)), "the confirmation queued at the exit was written");
        Assert.False(File.Exists(Pending(2)));
        Assert.Empty(Directory.EnumerateFiles(_h.Root, "*.tmp-*", SearchOption.AllDirectories));
        var notice = _log.Single("Kiln.Saves: the writer's task was asked to stop (the game is exiting");  // when it saw the stop
        Assert.True(notice.Text.Contains("with 2 write(s) queued; it writes them before it ends"), notice.Text);
        var line = _log.Single("Kiln.Saves: the writer's task was asked to stop with");                     // when it ended
        Assert.True(line.Text.Contains("with 2 write(s) queued; it wrote 2 before it ended"), line.Text);

        // after the exit began the pool takes no task: the next save is written on the calling thread, logged once
        var threads = WatchThreads();
        Bundles(30);
        Save(3);
        Bundles(40);
        Save(4);
        Assert.True(Store.Writer.Idle);
        Assert.True(File.Exists(Confirmed(4, 1004)));
        lock (threads) Assert.All(threads, t => Assert.Equal(Environment.CurrentManagedThreadId, t.Thread));
        Assert.Single(_log.Lines, l => l.Text.StartsWith("Kiln.Saves: the writer cannot run on Kiln's task pool here", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutThePoolASaveIsWrittenOnTheCallingThreadAsBeforeLoggedOnce()
    {
        ComponentTask.Owners = null;  // no host bound Kiln's task pool here (safe idle, C# tasks off)
        using var native = new FakeSavesTable();
        var threads = WatchThreads();
        Bundles(1);
        Dispatch(SavesNative.EvSaving, 100, 1);
        Dispatch(SavesNative.EvSnapshot, 101, 1, saveSeq: 100);
        Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);  // on disk before the pump returned: the world write never waits
        Assert.True(File.Exists(Pending(1)));
        Dispatch(SavesNative.EvWritten, 102, 1, saveSeq: 100, unix: 1001);
        Assert.True(File.Exists(Confirmed(1, 1001)));
        Bundles(2);
        Save(2);
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.False(Store.Writer.Started);
        lock (threads)
        {
            Assert.NotEmpty(threads);
            Assert.All(threads, t => Assert.Equal(Environment.CurrentManagedThreadId, t.Thread));
        }
        var line = _log.Single("Kiln.Saves: the writer cannot run on Kiln's task pool here");
        Assert.Contains("Kiln's task pool is not running in this process", line.Text);
        Assert.Contains(_log.Lines, l => l.Text.StartsWith("Kiln.Saves: staged mod data generation 2", StringComparison.Ordinal) &&
                                         l.Text.Contains("tick thread") && l.Text.Contains("all of it (Kiln's task pool cannot run the writer"));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
    }

    [Fact]
    public void WhenTheHostsPoolIsOffTheWriterRunsOnAThreadOfItsOwnNotOnTheTick()
    {
        // 0.2.0-dev.32.37, the owner's hosted world: a core and a Kiln.Host of two builds leave C# tasks off; every autosave held
        // the tick (0.3 to 3.7 s on a busy disk). A bound pool that is off now gets the writer's own thread.
        const string why = "the core is build 0.2.0-dev+1.aaaaaaa, Kiln.Host is build 0.2.0-dev+1.bbbbbbb: the task table is only used within one build";
        TestPool.Pool.Unavailable = why;
        try
        {
            using var native = new FakeSavesTable();
            var seen = new List<(int Thread, string? Name)>();
            WorldStore.IoHook = _ =>
            {
                lock (seen) seen.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.Name));
            };
            var before = TestPool.WriterAdmissions();
            Bundles(1);
            Save(1);
            Bundles(10);
            Save(2);
            Written();
            Assert.True(File.Exists(Confirmed(2, 1002)));
            Assert.False(File.Exists(Pending(2)));
            Assert.Equal(before, TestPool.WriterAdmissions());  // nothing was admitted on the pool that is off
            lock (seen)
            {
                Assert.NotEmpty(seen);
                Assert.All(seen, t => Assert.NotEqual(Environment.CurrentManagedThreadId, t.Thread));
                Assert.All(seen, t => Assert.Equal(SaveWriter.OwnThreadName, t.Name));
            }
            var line = _log.Single("Kiln.Saves: Kiln's task pool is off here");
            Assert.Contains(why, line.Text);
            Assert.Contains("a thread of its own", line.Text);
            Assert.DoesNotContain(_log.Lines, l => l.Text.Contains("cannot run on Kiln's task pool") || l.Text.Contains("all of it ("));
            // the thread stays between saves (one thread, no new one per save), and goes at a stop
            Assert.True(Store.Writer.Started);
            Assert.True(Store.Writer.Stop("test"), "the own thread did not stop");
            Assert.False(Store.Writer.Started);
            Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
        }
        finally
        {
            TestPool.Pool.Unavailable = null;
        }
    }

    // ---- the own thread while the pool is off (review 32.37: save integrity) ----

    private const string PoolOff = "the core is build 0.2.0-dev+1.aaaaaaa, Kiln.Host is build 0.2.0-dev+1.bbbbbbb: the task table is only used within one build";

    /// <summary>A file job as CharacterSync hands one over (a hosted player's sidecar): the thread it ran on.</summary>
    private static int FileJobThread(string root)
    {
        var ran = -1;
        Store.Writer.Background(new SaveWriter.FileJob
        {
            Epoch = 0, Root = root, WorldId = null, What = "a test sidecar",
            Work = () =>
            {
                Volatile.Write(ref ran, Environment.CurrentManagedThreadId);
                return default;
            },
        });
        return ran;  // -1: queued, not run yet
    }

    /// <summary>The next start on a folder (a crash's copy, or a closed world's), with the world file of <paramref name="revision"/>.</summary>
    private static WorldStore StartOn(string folder, string worldId, uint revision)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var store = new WorldStore();
        typeof(WorldStore).GetProperty("Root")!.SetValue(store, folder);
        typeof(WorldStore).GetProperty("WorldId")!.SetValue(store, worldId);
        typeof(WorldStore).GetField("_opened", hidden)!.SetValue(store, true);
        typeof(WorldStore).GetMethod("Load", hidden)!.Invoke(store, [revision, 1000 + revision]);
        return store;
    }

    private static int ValueIn(WorldStore store, int mod) =>
        int.Parse(store.FindBundle($"world/mod-{mod}")!.Keys["state"].Json!.Split(':')[1].TrimEnd('}'));

    [Fact]
    public void WithThePoolOffSavesBackToBackReadersAndSidecarsNeverOverlapAndKeepTheirOrder()
    {
        TestPool.Pool.Unavailable = PoolOff;
        try
        {
            using var native = new FakeSavesTable();
            var tick = Environment.CurrentManagedThreadId;
            var inside = 0;
            var overlaps = 0;
            var offTick = new List<string?>();
            WorldStore.IoHook = _ =>
            {
                if (Interlocked.Increment(ref inside) > 1) Interlocked.Increment(ref overlaps);
                if (Environment.CurrentManagedThreadId != tick) lock (offTick) offTick.Add(Thread.CurrentThread.Name);
                Thread.Sleep(2);  // a slow disk: the next save comes while this one is still being written
                Interlocked.Decrement(ref inside);
            };
            // another thread reads the folder as a backup does, and hands sidecars over, the whole time
            using var stop = new CancellationTokenSource();
            var reads = 0;
            var other = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    if (Store.Writer.TryExclusive("test reader", TimeSpan.FromSeconds(5), () =>
                        {
                            if (Interlocked.Increment(ref inside) > 1) Interlocked.Increment(ref overlaps);
                            Thread.Sleep(1);
                            Interlocked.Decrement(ref inside);
                            return 0;
                        }, out _))
                        Interlocked.Increment(ref reads);
                    FileJobThread(_h.Root);
                    Thread.Sleep(3);
                }
            });
            Until(() => Volatile.Read(ref reads) > 0, "the reader never got in");
            for (uint gen = 1; gen <= 8; gen++)
            {
                Bundles((int)gen * 10);
                Save(gen);
            }
            Written();
            stop.Cancel();
            Assert.True(other.Wait(Long));
            Written();
            Assert.Equal(0, Volatile.Read(ref overlaps));             // one job (or reader) at a time, whoever runs it
            Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);
            lock (offTick)
            {
                Assert.NotEmpty(offTick);
                Assert.All(offTick, n => Assert.Equal(SaveWriter.OwnThreadName, n));  // never a pool worker: the pool is off
            }
            for (uint gen = 1; gen <= 8; gen++)
            {
                Assert.True(File.Exists(Confirmed(gen, 1000 + gen)), $"generation {gen} confirmed");
                Assert.False(File.Exists(Pending(gen)), $"generation {gen}'s pending manifest deleted");
            }
            List<uint> staged;
            lock (_log.Lines)
                staged = _log.Lines.Select(l => l.Text).Where(t => t.StartsWith("Kiln.Saves: staged mod data generation ", StringComparison.Ordinal))
                    .Select(t => uint.Parse(t["Kiln.Saves: staged mod data generation ".Length..].Split(' ')[0])).ToList();
            Assert.Equal(staged.Order().ToList(), staged);           // written in the order they were handed over
            Assert.Empty(Directory.EnumerateFiles(_h.Root, "*.tmp-*", SearchOption.AllDirectories));
            WorldStore.IoHook = _hook;
            Assert.Equal(DataMatch.Exact, _h.Restart(8, new FakeInstanceWorld()));
            Assert.Equal(84, ValueIn(Store, 4));
        }
        finally
        {
            TestPool.Pool.Unavailable = null;
        }
    }

    [Fact]
    public void WithThePoolOffTheShutdownSaveIsWrittenBeforeTheExitEvenWhileTheOwnThreadIsMidWrite()
    {
        TestPool.Pool.Unavailable = PoolOff;
        try
        {
            using var native = new FakeSavesTable();
            Bundles(1);
            Save(1);
            Written();
            Assert.True(Store.Writer.Started);                       // the own thread waits for the next save
            // an autosave's staging is half written on the own thread (frozen before its rename) when the server stops
            var gate = FreezeAt("rename", out var reached);
            Bundles(20);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Assert.True(reached.Wait(Long), "the own thread never got there");
            // a crash now (kill -9) leaves revision 1's data: no torn file, the half-written staging is a temp file (copied
            // now, loaded at the end)
            var crash = Path.Combine(AppContext.BaseDirectory, "instance-tests", "own-crash-" + Guid.NewGuid().ToString("N"));
            _copies.Add(crash);
            foreach (var f in Directory.EnumerateFiles(_h.Root, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(crash, Path.GetRelativePath(_h.Root, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to);
            }
            // the shutdown save: the tick thread writes it itself, after the frozen job (nothing would wait for the own
            // thread at the exit); the freeze ends while it waits
            var tick = Environment.CurrentManagedThreadId;
            var shutdownThreads = new List<int>();
            ReleaseWhenAwaited(gate);
            Bundles(30);
            Dispatch(SavesNative.EvSaving, 300, 3, reason: SaveReason.Shutdown);
            Assert.True(gate.IsSet, "the shutdown save's staging did not wait for the job before it");
            Assert.True(File.Exists(Pending(3)));                    // on disk before the pump returned
            WorldStore.IoHook = _ => { lock (shutdownThreads) shutdownThreads.Add(Environment.CurrentManagedThreadId); };
            Dispatch(SavesNative.EvSnapshot, 301, 3, saveSeq: 300, reason: SaveReason.Shutdown);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Dispatch(SavesNative.EvWritten, 302, 3, saveSeq: 300, unix: 1003, reason: SaveReason.Shutdown);
            // when the pump returns (the process may end now) everything is on disk and the own thread is going
            Assert.True(Store.Writer.Idle);
            Assert.True(File.Exists(Confirmed(3, 1003)));
            Assert.False(File.Exists(Pending(3)));
            Assert.Empty(Directory.EnumerateFiles(_h.Root, "*.tmp-*", SearchOption.AllDirectories));
            lock (shutdownThreads) Assert.All(shutdownThreads, t => Assert.Equal(tick, t));
            foreach (var what in new[] { "Kiln.Saves: staged mod data generation 3 ", "Kiln.Saves: confirmed mod data generation 3 " })
                Assert.Contains(_log.Lines, l => l.Text.StartsWith(what, StringComparison.Ordinal) && l.Text.Contains("all of it (") &&
                                                 l.Text.Contains("the writer's own thread would not outlive the process exit"));
            Until(() => !Store.Writer.Started, "the own thread ended after the shutdown save");
            // a file job after it (a closing event's late sidecar) is written before the call returns, not on a thread
            // the exit would cut off
            Assert.Equal(tick, FileJobThread(_h.Root));
            Assert.False(Store.Writer.Started);
            _log.Single("Kiln.Saves: the shutdown save or a world close while Kiln's task pool is off");
            WorldStore.IoHook = _hook;
            Assert.Equal(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld()));
            Assert.Equal(34, ValueIn(Store, 4));
            // the crash copy is loaded only now: a load reads the folder only while the writer writes nothing (TryExclusive,
            // the shared writer), and while it was frozen that load would have been deferred, not read
            var afterCrash = StartOn(crash, "instances-unit", 1);
            Assert.Equal(DataMatch.Exact, afterCrash.Match);
            Assert.Equal(5, ValueIn(afterCrash, 4));
        }
        finally
        {
            TestPool.Pool.Unavailable = null;
        }
    }

    [Fact]
    public void WithThePoolOffAWorldSwitchWaitsForTheClosedWorldsFilesAndTheNextWorldWritesOnlyItsOwn()
    {
        TestPool.Pool.Unavailable = PoolOff;
        using var next = new TempFolder();
        try
        {
            using var native = new FakeSavesTable();
            var tick = Environment.CurrentManagedThreadId;
            var worldA = _h.Root;
            Bundles(1);
            Save(1);
            Written();
            // world A's last autosave is still being written on the own thread (slow renames) when the game closes it
            var aOps = new List<(int Thread, string Op)>();
            var confirming = false;
            var release = new ManualResetEventSlim();
            var held = new ManualResetEventSlim();
            _gates.Add(release);
            WorldStore.IoHook = op =>
            {
                lock (aOps) aOps.Add((Environment.CurrentManagedThreadId, op));
                if (op != "delete" || Environment.CurrentManagedThreadId == tick || !Volatile.Read(ref confirming)) return;
                held.Set();
                release.Wait(Long);
            };
            Bundles(10);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Volatile.Write(ref confirming, true);
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            Assert.True(held.Wait(Long), "the own thread never got there");
            Assert.False(Store.Writer.Idle);                       // its confirmation is still going
            ReleaseWhenAwaited(release);
            Store.CloseWorld();                                    // the hosted world closes: it waits for them
            Assert.True(release.IsSet, "the close did not wait for the writer");
            Assert.True(Store.Writer.Idle);
            Assert.True(File.Exists(Confirmed(2, 1002)));
            Assert.False(File.Exists(Pending(2)));
            int aCount;
            lock (aOps) aCount = aOps.Count;
            // between the worlds (closing events, the next world's first steps): written on the calling thread
            Assert.Equal(tick, FileJobThread(worldA));
            // world B opens in its own folder and saves; its files go there only, on the own thread again
            Store.Reopenable();
            OpenFolder(next.Path, "world-b");
            for (var i = 0; i < 5; i++) Store.GetBundleRaw($"world/mod-{i}", $"mod-{i}").Keys.Clear();
            Bundles(500);
            Save(1);
            Written();
            lock (aOps)
            {
                Assert.Contains(aOps.Skip(aCount), t => t.Thread != tick);  // B's save ran on the own thread
            }
            Assert.True(File.Exists(Path.Combine(next.Path, "manifests", "0000000001-1001.json")));
            Assert.False(File.Exists(Path.Combine(worldA, "manifests", "0000000001.pending.json")));
            Assert.Empty(Directory.EnumerateFiles(worldA, "*.tmp-*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(next.Path, "*.tmp-*", SearchOption.AllDirectories));
            WorldStore.IoHook = _hook;
            var a = StartOn(worldA, "instances-unit", 2);
            Assert.Equal(DataMatch.Exact, a.Match);
            Assert.Equal(14, ValueIn(a, 4));                          // world A's own last save, untouched by B
            var b = StartOn(next.Path, "world-b", 1);
            Assert.Equal(DataMatch.Exact, b.Match);
            Assert.Equal(504, ValueIn(b, 4));
        }
        finally
        {
            Store.CloseWorld();
            TestPool.Pool.Unavailable = null;
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "instance-tests", "switch-" + Guid.NewGuid().ToString("N"));

        public TempFolder()
        {
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "manifests"));
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "blobs"));
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void ARunnerThatDoesNotStartNeverStrandsAJob()
    {
        SetKnob("StartGrace", TimeSpan.FromMilliseconds(500));
        using var native = new FakeSavesTable();
        Bundles(1);
        Save(1);
        Written();
        Assert.True(Store.Writer.Stop("before the busy pool"));
        // every pool worker busy with another owner's work: an admitted runner stays queued
        using var release = new ManualResetEventSlim();
        _gates.Add(release);
        var running = 0;
        var blockers = Enumerable.Range(0, 4).Select(i => new ComponentTask(0x88000 + (ulong)i, "other", "blocker", _ =>
        {
            Interlocked.Increment(ref running);
            release.Wait(Busy);
        }).Start()).ToList();
        Until(() => Volatile.Read(ref running) == 4, "the blockers hold every worker");
        Bundles(10);
        Dispatch(SavesNative.EvSaving, 200, 2);
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);  // queued for the runner, which cannot start
        Assert.True(Store.Writer.Started);
        // review 1: the world write must not wait out its own 6 s bound (and then go without the manifest): Kiln.Saves'
        // start check writes the queued staging once the runner has not started within the grace
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Assert.True(File.Exists(Pending(2)));
        Assert.Contains(_log.Lines, l => l.Text.StartsWith("Kiln.Saves: staged mod data generation 2", StringComparison.Ordinal) &&
                                         l.Text.Contains("start check (the writer's pool task had not started)"));
        Thread.Sleep(600);                                          // past the grace
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);  // written on this thread: the runner has not started
        Assert.True(Store.Writer.Idle);
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.False(File.Exists(Pending(2)));
        Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);
        _log.Single("Kiln.Saves: the writer's task (kiln.saves/SaveWriter) has not started");
        release.Set();
        foreach (var b in blockers) Assert.True(b.WaitEnded(Long));
        Bundles(20);
        Save(3);                                                    // the runner started late, found nothing, or a new one runs
        Written();
        Assert.True(File.Exists(Confirmed(3, 1003)));
        Assert.Equal(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld()));
    }

    /// <summary>Late calls (1.0): a timer or a thread made inside a mod's call captures that mod's flow, and once that mod unloads
    /// what it does with no mod on the thread reads as the mod's late call. The writer's start check (it re-arms while the
    /// runner has not started and writes every mod's queued jobs) and its own thread (while the pool is off) are Kiln's, for
    /// the session: they start with no mod's flow, whoever's save made them.</summary>
    [Fact]
    public void TheStartCheckAndTheOwnThreadNeverCarryTheFlowOfTheModWhoseSaveMadeThem()
    {
        var mod = HostAccess.CreateContext(new ModInfo("saver", "saver", "1.0", "."), 0x9100, ".");
        var tick = Environment.CurrentManagedThreadId;
        var off = new List<(string? Thread, ModContext? Flowed)>();
        WorldStore.IoHook = _ =>
        {
            if (Environment.CurrentManagedThreadId != tick)
                lock (off) off.Add((Thread.CurrentThread.Name, ModAttribution.FlowedMod));
        };
        void AsTheMod(Action save)
        {
            var previous = ModAttribution.Enter(mod);
            try { save(); }
            finally { ModAttribution.Restore(previous); }
        }

        // the start check: every pool worker busy, so the runner admitted in the mod's save does not start and the check writes
        SetKnob("StartGrace", TimeSpan.FromMilliseconds(500));
        using var native = new FakeSavesTable();
        Bundles(1);
        Save(1);
        Written();
        Assert.True(Store.Writer.Stop("before the busy pool"));
        using var release = new ManualResetEventSlim();
        _gates.Add(release);
        var running = 0;
        var blockers = Enumerable.Range(0, 4).Select(i => new ComponentTask(0x89000 + (ulong)i, "other", "blocker", _ =>
        {
            Interlocked.Increment(ref running);
            release.Wait(Busy);
        }).Start()).ToList();
        Until(() => Volatile.Read(ref running) == 4, "the blockers hold every worker");
        lock (off) off.Clear();
        Bundles(10);
        AsTheMod(() =>
        {
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
        });
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Assert.Contains(_log.Lines, l => l.Text.Contains("start check (the writer's pool task had not started)"));
        lock (off)
        {
            Assert.NotEmpty(off);
            Assert.All(off, e => Assert.Null(e.Flowed));
        }
        Thread.Sleep(600);
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
        release.Set();
        foreach (var b in blockers) Assert.True(b.WaitEnded(Long));
        Assert.True(Store.Writer.Stop("before the pool goes off"));

        // the own thread: the pool is off, so the mod's save makes the writer's thread
        TestPool.Pool.Unavailable = "off for this test";
        try
        {
            lock (off) off.Clear();
            Bundles(20);
            AsTheMod(() => Save(3));
            Written();
            Assert.True(File.Exists(Confirmed(3, 1003)));
            lock (off)
            {
                Assert.Contains(off, e => e.Thread == SaveWriter.OwnThreadName);
                Assert.All(off, e => Assert.Null(e.Flowed));
            }
        }
        finally
        {
            Store.Writer.Stop("test");
            TestPool.Pool.Unavailable = null;
        }
    }

    [Fact]
    public void ARunnerThatWaitsForJobsEndsAtOnceWhenThePoolAsksItToStop()
    {
        const ulong exiting = 0xE818;
        ComponentTask.Owners = c => c == SaveWriter.Component ? exiting : 0;
        SetKnob("IdleLinger", TimeSpan.FromMinutes(10));  // far past this test's wait
        using var native = new FakeSavesTable();
        Bundles(1);
        Save(1);
        Written();
        var runner = Store.Writer.Runner;
        Assert.NotNull(runner);
        TestPool.Pool.SealOwner(exiting);                 // the exit: the pool asks it to stop while it waits
        Assert.True(runner!.WaitEnded(Long), "it waited out its linger");
        Assert.False(Store.Writer.Started);
        Assert.True(File.Exists(Confirmed(1, 1001)));
    }

    [Fact]
    public void ARunnerStillQueuedWhenTheExitBeginsLeavesNoSaveBehind()
    {
        const ulong exiting = 0xE819;
        ComponentTask.Owners = c => c == SaveWriter.Component ? exiting : 0;
        SetKnob("StartGrace", TimeSpan.FromMilliseconds(500));
        using var native = new FakeSavesTable();
        Bundles(1);
        Save(1);
        Written();
        Assert.True(Store.Writer.Stop("before the busy pool"));
        using var release = new ManualResetEventSlim();
        _gates.Add(release);
        var running = 0;
        var blockers = Enumerable.Range(0, 4).Select(i => new ComponentTask(0x89000 + (ulong)i, "other", "blocker", _ =>
        {
            Interlocked.Increment(ref running);
            release.Wait(Busy);
        }).Start()).ToList();
        Until(() => Volatile.Read(ref running) == 4, "the blockers hold every worker");
        Bundles(10);
        Dispatch(SavesNative.EvSaving, 200, 2);
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);  // queued for a runner the pool has not started
        var runner = Store.Writer.Runner;
        Assert.NotNull(runner);
        TestPool.Pool.SealOwner(exiting);                          // the exit: the queued runner is cancelled, never runs
        Until(() => runner!.IsTerminal, "the queued runner ended cancelled");
        Assert.Equal(KilnTaskState.Cancelled, runner!.State);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);  // the start check wrote the staging
        Assert.True(File.Exists(Pending(2)));
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);  // the pool takes no task now: written here
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.False(File.Exists(Pending(2)));
        Assert.True(Store.Writer.Idle);
        release.Set();
        foreach (var b in blockers) Assert.True(b.WaitEnded(Long));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
    }

    [Fact]
    public void ThePoolAndTheSynchronousPathWriteTheSameFiles()
    {
        using var native = new FakeSavesTable();
        var pool = Folder(onPool: true);
        Assert.True(Store.Writer.Stop("the pool's run is done"));  // no runner left to take the synchronous run's jobs
        using var other = new InstanceHarness();  // a new folder for the same saves; _h's is deleted at the end as usual
        ComponentTask.Owners = null;
        var sync = Folder(onPool: false, other);
        var a = Files(pool);
        var b = Files(sync);
        Assert.Equal(a.Keys.Order(), b.Keys.Order());
        foreach (var (name, bytes) in a)
            Assert.True(bytes.AsSpan().SequenceEqual(b[name]),
                $"{name} differs between the pool and the synchronous path: pool {System.Text.Encoding.UTF8.GetString(bytes)} sync {System.Text.Encoding.UTF8.GetString(b[name])}");

        Dictionary<string, byte[]> Files(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), f => Normalize(f));
    }

    /// <summary>Three saves of the same data into this harness's folder; a copy of the folder after them.</summary>
    private string Folder(bool onPool, InstanceHarness? h = null)
    {
        h ??= _h;
        var threads = WatchThreads();
        for (var i = 0; i < 5; i++) Store.GetBundleRaw($"world/mod-{i}", $"mod-{i}").Keys.Clear();  // what an earlier run left
        Bundles(1);
        Save(1);
        Store.GetBundleRaw("world/mod-0", "mod-0").Keys["state"].Json = "{\"v\":100}";
        Save(2);
        Store.GetBundleRaw("world/mod-3", "mod-3").Keys["extra"] = new WorldStore.Slot { Json = "{\"list\":[1,2,3]}" };
        Save(3, SaveReason.Request);
        Written();
        lock (threads) Assert.Equal(onPool, threads.All(t => TestPool.Pool.IsWorker(t.Thread)));
        var copy = Path.Combine(AppContext.BaseDirectory, "instance-tests", "same-" + Guid.NewGuid().ToString("N"));
        _copies.Add(copy);
        foreach (var f in Directory.EnumerateFiles(h.Root, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(copy, Path.GetRelativePath(h.Root, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
        }
        return copy;
    }

    /// <summary>A file's bytes; a manifest's with its clock times taken out (createdUnixMs, committedUnixMs: the only
    /// fields that name the clock).</summary>
    private static byte[] Normalize(string file)
    {
        var bytes = File.ReadAllBytes(file);
        if (!file.Contains($"{Path.DirectorySeparatorChar}manifests{Path.DirectorySeparatorChar}")) return bytes;
        var doc = JsonNode.Parse(bytes)!.AsObject();
        foreach (var key in doc.Select(kv => kv.Key).Where(k => k.EndsWith("UnixMs", StringComparison.Ordinal)).ToList()) doc.Remove(key);
        return System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString());
    }

    private sealed class LogCapture : IKilnBackend
    {
        public readonly List<(LogLevel Level, string Text)> Lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;

        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (Lines) Lines.Add((level, text));
        }

        public (LogLevel Level, string Text) Single(string start)
        {
            lock (Lines) return Assert.Single(Lines, l => l.Text.StartsWith(start, StringComparison.Ordinal));
        }
    }
}
