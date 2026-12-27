// SPDX-License-Identifier: MIT
// Kiln.Saves' background writer (0.2.0-dev.29.3, issue #39) keeps every guarantee the tick thread's own writes gave:
// a world file never reaches the disk before its generation's pending manifest (kiln.saves' stage barrier), the pending
// manifest comes before its confirmation, a crash at any point of the writer leaves what a crash left before, and a
// reload, a world close or the shutdown save waits for what is still being written. A "crash" here is the writer frozen
// on one file operation while the test copies the folder, which is what kill -9 at that moment leaves on disk.
using System.Reflection;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public class WriterOrderTests : IDisposable
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly InstanceHarness _h = new();
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly List<string> _copies = [];

    private readonly List<Freeze> _freezes = [];

    private readonly TimeSpan _grace = SaveWriter.StartGrace;

    // A runner a busy machine starts late stays the runner: past its grace the next jobs would run on the test's thread,
    // which no freeze stops.
    public WriterOrderTests() => SaveWriter.StartGrace = Long;

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
        WorldStore.IoHook = _hook;
        foreach (var f in _freezes) f.Release();  // a test that failed while the writer was frozen lets it go on
        _h.Dispose();
        SaveWriter.StartGrace = _grace;
        foreach (var c in _copies)
            try
            {
                Directory.Delete(c, recursive: true);
            }
            catch (IOException)
            {
            }
    }

    private string Pending(uint revision) => Path.Combine(_h.Root, "manifests", $"{revision:D10}.pending.json");
    private string Confirmed(uint revision, uint unix) => Path.Combine(_h.Root, "manifests", $"{revision:D10}-{unix}.json");

    private static void FiveBundles(int value)
    {
        for (var i = 0; i < 5; i++)
            Store.GetBundleRaw($"world/mod-{i}", $"mod-{i}").Keys["state"] = new WorldStore.Slot { Json = $"{{\"v\":{value + i}}}" };
    }

    private static void Set(int mod, int value) => Store.GetBundleRaw($"world/mod-{mod}", $"mod-{mod}").Keys["state"].Json = $"{{\"v\":{value}}}";

    private static int Value(WorldStore store, int mod) =>
        int.Parse(store.FindBundle($"world/mod-{mod}")!.Keys["state"].Json!.Split(':')[1].TrimEnd('}'));

    private static void Dispatch(uint kind, ulong seq, uint revision, ulong saveSeq = 0, uint unix = 0, SaveReason reason = SaveReason.Autosave) =>
        typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new SavesNative.Event { Kind = kind, Seq = seq, Revision = revision, SaveSeq = saveSeq, WorldUnix = unix, Reason = (uint)reason }]);

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    /// <summary>A whole save through the events, the world write waiting as kiln.saves' barrier makes it wait.</summary>
    private static void SaveThroughEvents(uint gen, ulong seq, SaveReason reason = SaveReason.Autosave, Action? beforeTheConfirmation = null)
    {
        Dispatch(SavesNative.EvSaving, seq, gen, reason: reason);
        Dispatch(SavesNative.EvSnapshot, seq + 1, gen, saveSeq: seq, reason: reason);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        beforeTheConfirmation?.Invoke();
        Dispatch(SavesNative.EvWritten, seq + 2, gen, saveSeq: seq, unix: 1000 + gen, reason: reason);
    }

    /// <summary>The writer stops before its <paramref name="nth"/> file operation named <paramref name="op"/> (on the writer's
    /// thread) until <see cref="Freeze.Release"/>.</summary>
    internal sealed class Freeze
    {
        private readonly ManualResetEventSlim _reached = new(), _gate = new();
        private int _seen;

        public Freeze(string op, int nth = 1, int tick = -1, TimeSpan? gate = null)
        {
            var hold = gate ?? Long;
            var tickThread = tick < 0 ? Environment.CurrentManagedThreadId : tick;
            WorldStore.IoHook = o =>
            {
                if (o != op || Environment.CurrentManagedThreadId == tickThread || Interlocked.Increment(ref _seen) != nth) return;
                _reached.Set();
                if (!_gate.Wait(hold)) GaveUp = true;  // never for good: a failed test must not leave the writer stuck
            };
        }

        public void Reached() => Assert.True(_reached.Wait(Long), "the writer never got there");

        public void Release() => _gate.Set();

        public bool Released => _gate.IsSet;

        /// <summary>The hold ran out before anyone released the writer: what was checked waited for the disk.</summary>
        public bool GaveUp { get; private set; }

        /// <summary>Releases the writer once it stands here and someone waits for it (a drain, a reader, a stop), so the
        /// waiting a test checks has begun. On a thread of its own: the test's thread is the one that waits.</summary>
        public void ReleaseWhenAwaited() => new Thread(() =>
        {
            while (!Released)
                if (_reached.IsSet && SaveWriter.Shared.Awaited) Release();
                else Thread.Sleep(1);
        }) { IsBackground = true }.Start();
    }

    private Freeze FreezeAt(string op, int nth = 1, TimeSpan? gate = null)
    {
        var f = new Freeze(op, nth, gate: gate);
        _freezes.Add(f);
        return f;
    }

    /// <summary>What kill -9 now leaves: the sidecar folder as it is on disk this moment.</summary>
    private string CopyAsACrashLeavesIt()
    {
        var copy = Path.Combine(AppContext.BaseDirectory, "instance-tests", "crash-" + Guid.NewGuid().ToString("N"));
        foreach (var f in Directory.EnumerateFiles(_h.Root, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(copy, Path.GetRelativePath(_h.Root, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
        }
        Directory.CreateDirectory(Path.Combine(copy, "manifests"));
        Directory.CreateDirectory(Path.Combine(copy, "blobs"));
        _copies.Add(copy);
        return copy;
    }

    /// <summary>The next start, on that folder, with the world file of <paramref name="revision"/> on disk.</summary>
    private static WorldStore StartOn(string folder, uint revision, string world = "instances-unit")
    {
        var store = new WorldStore();
        typeof(WorldStore).GetProperty("Root")!.SetValue(store, folder);
        typeof(WorldStore).GetProperty("WorldId")!.SetValue(store, world);
        typeof(WorldStore).GetField("_opened", Hidden)!.SetValue(store, true);
        typeof(WorldStore).GetMethod("Load", Hidden)!.Invoke(store, [revision, 1000 + revision]);
        return store;
    }

    [Fact]
    public void TheTickThreadReturnsBeforeTheFilesAndTheWorldWriteWaitsForThem()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        SaveThroughEvents(1, 100);
        Written();
        Set(0, 10);
        var freeze = FreezeAt("rename");                    // the new blob's rename: nothing of generation 2 in place yet
        Dispatch(SavesNative.EvSaving, 200, 2);
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
        freeze.Reached();
        Assert.True(FakeSavesTable.Issued > FakeSavesTable.Done);   // kiln.saves holds the world write: the writer is behind
        Assert.False(File.Exists(Pending(2)));
        // the world write does not go while the manifest is not there
        Assert.Throws<TimeoutException>(() => FakeSavesTable.WaitLikeTheWorldWrite(TimeSpan.Zero));
        freeze.Release();
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Assert.True(File.Exists(Pending(2)));                  // when it may go, the pending manifest is on disk
        Assert.Equal(FakeSavesTable.Issued, FakeSavesTable.Done);
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
        Assert.Equal(10, Value(Store, 0));
    }

    [Fact]
    public void ACrashAtAnyPointOfTheWriterLeavesWhatACrashLeftBefore()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        SaveThroughEvents(1, 100);
        Written();
        Set(0, 10);

        // 1. During the staging (its blob is in place, its manifest is not): the world write has not happened (the
        //    barrier), so the world file on disk is revision 1, whose generation is confirmed.
        var freeze = FreezeAt("create", nth: 2);
        Dispatch(SavesNative.EvSaving, 200, 2);
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
        freeze.Reached();
        var crash = CopyAsACrashLeavesIt();
        freeze.Release();
        var after = StartOn(crash, 1);
        Assert.Equal(DataMatch.Exact, after.Match);
        Assert.Equal(1, Value(after, 0));

        // 2. After the world write, before the confirmation is in place: generation 2, staged, with its own data.
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        freeze = FreezeAt("rename");
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
        freeze.Reached();
        crash = CopyAsACrashLeavesIt();
        freeze.Release();                                      // (the next start's load waits for the writer)
        after = StartOn(crash, 2);
        Assert.Equal(DataMatch.Staged, after.Match);
        Assert.Equal(10, Value(after, 0));

        // 3. The confirmation in place, the pending manifest not deleted yet: generation 2, exact.
        Written();
        Set(1, 20);
        freeze = FreezeAt("delete");
        SaveThroughEvents(3, 300);
        freeze.Reached();
        crash = CopyAsACrashLeavesIt();
        freeze.Release();
        after = StartOn(crash, 3);
        Assert.Equal(DataMatch.Exact, after.Match);
        Assert.Equal(20, Value(after, 1));
        Written();
        Assert.False(File.Exists(Pending(3)));
        Assert.True(File.Exists(Confirmed(3, 1003)));
        Assert.Empty(Directory.EnumerateFiles(_h.Root, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void TheSnapshotStagingReplacesTheRequestsStagingWhileItWaitsAndTheWorldWriteWaitsForTheNewest()
    {
        using var native = new FakeSavesTable();
        var log = new Capture();
        var backend = Backend.Current;
        try
        {
            Backend.Current = log;
            FiveBundles(1);
            SaveThroughEvents(1, 100);
            Written();
            var freeze = FreezeAt("delete");                // the writer is busy with generation 2's confirmation (a save that
            SaveThroughEvents(2, 200);                         // changed nothing), frozen on deleting its pending manifest
            freeze.Reached();
            var writes = Interlocked.Read(ref WorldStore.FilesWritten);
            Set(2, 30);
            Dispatch(SavesNative.EvSaving, 300, 3);            // queued behind the frozen confirmation
            Set(3, 40);                                        // the last simulation step changed more
            Dispatch(SavesNative.EvSnapshot, 301, 3, saveSeq: 300);   // replaces the save request's staging, never written
            var issued = FakeSavesTable.Issued;
            freeze.Release();
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Assert.Equal(issued, FakeSavesTable.Done);
            Assert.Equal(3L, Interlocked.Read(ref WorldStore.FilesWritten) - writes);  // two new blobs and one manifest, once
            var line = log.Single("Kiln.Saves: staged mod data generation 3 (autosave, snapshot staging)");
            Assert.Contains("replacing the earlier staging of this save before it was written (one write per save)", line.Text);
            Assert.DoesNotContain(log.Lines, l => l.Text.StartsWith("Kiln.Saves: staged mod data generation 3 (autosave):", StringComparison.Ordinal));
            Dispatch(SavesNative.EvWritten, 302, 3, saveSeq: 300, unix: 1003);
            Assert.Equal(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld()));
            Assert.Equal(30, Value(Store, 2));
            Assert.Equal(40, Value(Store, 3));
        }
        finally
        {
            Written();
            Backend.Current = backend;
        }
    }

    [Fact]
    public void PruningStopsForAStagingSoTheWorldWriteDoesNotWaitForItAndRunsAgainAtTheNextConfirmation()
    {
        using var native = new FakeSavesTable();
        _h.WriteCurrentWorld(1);
        var log = new Capture();
        var backend = Backend.Current;
        try
        {
            Backend.Current = log;
            FiveBundles(1);
            SaveThroughEvents(1, 100);
            Written();
            typeof(WorldStore).GetField("_commits", Hidden)!.SetValue(Store, 10);   // the next confirmation prunes
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            _h.WriteCurrentWorld(2);
            var freeze = FreezeAt("list");                  // pruning's first folder listing
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            freeze.Reached();
            var tick = Environment.CurrentManagedThreadId;
            var after = new List<string>();                  // the writer's file operations from here on
            WorldStore.IoHook = op =>
            {
                if (Environment.CurrentManagedThreadId != tick)
                    lock (after) after.Add(op);
            };
            Set(0, 50);
            Dispatch(SavesNative.EvSaving, 300, 3);           // a staging comes while pruning runs
            Dispatch(SavesNative.EvSnapshot, 301, 3, saveSeq: 300);   // (the save's last staging: the world write waits for it)
            freeze.Release();
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Written();
            WorldStore.IoHook = _hook;
            // pruning stops at its next file: after the listing it stood on, the writer's next operation is the staging's
            // first look for a blob, not another of pruning's reads, listings or deletes
            Assert.Equal("check", after.First(op => op != "folder"));
            Assert.Contains("(stopped for a staging; it runs again at the next confirmation)", log.Single("Kiln.Saves: confirmed mod data generation 2 ").Text);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            _h.WriteCurrentWorld(3);
            Dispatch(SavesNative.EvWritten, 302, 3, saveSeq: 300, unix: 1003);
            Written();
            var third = log.Single("Kiln.Saves: confirmed mod data generation 3 ").Text;
            Assert.Contains("; pruning ", third);                // the 12th confirmation prunes, as the 11th's stopped
            Assert.DoesNotContain("stopped", third);
        }
        finally
        {
            WorldStore.IoHook = _hook;
            Written();
            Backend.Current = backend;
        }
    }

    [Fact]
    public void AReloadWhileTheWriterRunsWaitsForItAndFindsTheConfirmation()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        SaveThroughEvents(1, 100);
        Written();
        Set(4, 60);
        Freeze? freeze = null;                                 // its confirmation stops before deleting the pending file
        SaveThroughEvents(2, 200, beforeTheConfirmation: () => freeze = FreezeAt("delete"));
        freeze!.Reached();
        Assert.False(Store.Writer.Idle);
        freeze.ReleaseWhenAwaited();
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));   // the load waited for it
        Assert.True(freeze.Released, "the load did not wait for the writer");
        Assert.Equal(60, Value(Store, 4));
        Assert.False(File.Exists(Pending(2)));
    }

    [Fact]
    public void TheShutdownSavesConfirmationAndAWorldCloseWaitForTheWriter()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        SaveThroughEvents(1, 100);
        Written();
        Set(1, 70);
        var limit = SaveWriter.DrainLimit;
        try
        {
            SaveWriter.DrainLimit = Long;
            // The process ends soon after: the tick thread waits for it. (With the pool off it writes the confirmation
            // itself, and no freeze stops that thread.)
            SaveThroughEvents(2, 200, SaveReason.Shutdown, () => FreezeAt("delete").ReleaseWhenAwaited());
            Assert.True(Store.Writer.Idle);
            Assert.True(File.Exists(Confirmed(2, 1002)));
            Set(2, 80);
            Freeze? freeze = null;                             // an autosave's confirmation, then the world closes
            SaveThroughEvents(3, 300, beforeTheConfirmation: () => freeze = FreezeAt("delete"));
            freeze!.Reached();
            Assert.False(Store.Writer.Idle);
            freeze.ReleaseWhenAwaited();
            Store.CloseWorld();
            Assert.True(freeze.Released, "the close did not wait for the writer");
            Assert.True(Store.Writer.Idle);
            Assert.True(File.Exists(Confirmed(3, 1003)));
        }
        finally
        {
            SaveWriter.DrainLimit = limit;
        }
        WorldStore.IoHook = _hook;
        var after = StartOn(_h.Root, 3);
        Assert.Equal(DataMatch.Exact, after.Match);
        Assert.Equal(80, Value(after, 2));
    }

    [Theory]
    [InlineData(false, true)]   // a build whose world write is not hooked: nothing would hold the world write
    [InlineData(true, false)]   // a kiln.saves older than 0.2.0-dev.29.3: no stage_progress in its table
    public void WithoutTheStageBarrierTheTickThreadWritesItsFilesItselfAsBefore(bool barrier, bool appended)
    {
        using var native = new FakeSavesTable(barrier, appended);
        FiveBundles(1);
        var tick = Environment.CurrentManagedThreadId;
        var elsewhere = new List<string>();                    // file operations off the tick thread
        WorldStore.IoHook = op =>
        {
            if (Environment.CurrentManagedThreadId != tick)
                lock (elsewhere) elsewhere.Add(op);
        };
        Dispatch(SavesNative.EvSaving, 100, 1);
        Assert.True(File.Exists(Pending(1)));                  // on disk before the game's snapshot, as before
        Assert.Equal(0L, FakeSavesTable.ProgressCalls);
        Dispatch(SavesNative.EvSnapshot, 101, 1, saveSeq: 100);
        Dispatch(SavesNative.EvWritten, 102, 1, saveSeq: 100, unix: 1001);
        WorldStore.IoHook = _hook;
        Assert.Empty(elsewhere);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld()));
    }

    [Fact]
    public void TheWriterGivesItsThreadBackAfterItsFilesAndTheNextSaveStartsItAgain()
    {
        // The seam an executor of Kiln's own can take over: start (the first job), enqueue, drain, stop.
        using var native = new FakeSavesTable();
        FiveBundles(1);
        Freeze? freeze = null;                                 // held in its first confirmation: the runner is there
        SaveThroughEvents(1, 100, beforeTheConfirmation: () => freeze = FreezeAt("delete"));
        freeze!.Reached();
        Assert.True(Store.Writer.Started);
        freeze.ReleaseWhenAwaited();
        Assert.True(Store.Writer.Stop("test", Long));         // its confirmation first, then the thread ends
        Assert.False(Store.Writer.Started);
        Assert.True(File.Exists(Confirmed(1, 1001)));
        Set(0, 90);
        SaveThroughEvents(2, 200, beforeTheConfirmation: () => freeze = FreezeAt("delete"));
        freeze.Reached();
        Assert.True(Store.Writer.Started);
        freeze.ReleaseWhenAwaited();
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
        Assert.Equal(90, Value(Store, 0));
    }

    // ---- review round 1 ----

    private string Temp(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "instance-tests", name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _copies.Add(dir);
        return dir;
    }

    [Theory]
    [InlineData("corrupt blob")]
    [InlineData("wrong world")]
    [InlineData("wrong revision")]
    [InlineData("wrong timestamp")]
    [InlineData("null revision")]
    [InlineData("unknown format")]
    [InlineData("duplicate bundles")]
    public void ABackupAndReloadRejectTheSameDamagedConfirmation(string damage)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        Set(0, 22);
        _h.StageOnly(1);
        Written();
        var path = Confirmed(1, 1001);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path))!;
        switch (damage)
        {
            case "corrupt blob":
                var blob = Assert.Single(Store.BlobsOf(path).Except(Store.BlobsOf(Pending(1))));
                File.WriteAllBytes(blob, new byte[new FileInfo(blob).Length]);
                break;
            case "wrong world": manifest["world"] = Guid.NewGuid().ToString(); break;
            case "wrong revision": manifest["revision"] = 2; break;
            case "wrong timestamp": manifest["worldUnix"] = 1002; break;
            case "null revision": manifest["revision"] = null; break;
            case "unknown format": manifest["format"] = 999; break;
        }
        File.WriteAllText(path, damage == "duplicate bundles" ? "{\"bundles\":{},\"bundles\":{}}" : manifest.ToJsonString());
        var backup = SavesBackups.Create("recover", 1, 1001, SaveReason.Backup);
        var copy = Path.Combine(backup.Directory, "worlds", world.ToString());
        Assert.True(File.Exists(Path.Combine(copy, "manifests", Path.GetFileName(Pending(1)))));
        var restored = StartOn(copy, 1, world.ToString());
        Assert.Equal(DataMatch.Staged, restored.Match);
        Assert.Equal(22, Value(restored, 0));
        Assert.Equal(DataMatch.Staged, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(22, Value(Store, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABackupRefusesADifferentWorldFileAtTheSameRevision(bool otherWorld)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FiveBundles(1);
        _h.Save(1);
        FakeSavesTable.WriteWorldHeader(file, otherWorld ? Guid.NewGuid() : world, 1, 1001);
        Assert.Throws<InvalidOperationException>(() => SavesBackups.Create("stale", 1, otherWorld ? 1001u : 2001u, SaveReason.Backup));
        Assert.Empty(SavesBackups.List());
    }

    [Fact]
    public void AnUnknownClockCannotPromoteAnOldTimelineOverAStaging()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        _h.Save(1);
        Set(0, 2);
        _h.Save(2);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Set(0, 42);
        _h.StageOnly(2);
        Written();
        Assert.Equal(Pending(2), Store.UsableManifest(2, 0));
        Assert.Equal(DataMatch.Staged, _h.Restart(2, new FakeInstanceWorld(), unix: 0, tick: false));
        Assert.Equal(42, Value(Store, 0));
        Store.Commit(2, 0, SaveReason.Request);
        Written();
        Assert.Equal(Confirmed(2, 0), Store.UsableManifest(2, 0));
        Assert.Equal(DataMatch.Staged, _h.Restart(2, new FakeInstanceWorld(), unix: 0, tick: false));
        Assert.Equal(42, Value(Store, 0));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(2, Value(Store, 0));
    }

    [Fact]
    public void AClockRollbackDoesNotMakeTheLargestTimestampAnExactMatch()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        _h.Save(1);
        Set(0, 2);
        _h.Save(2);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Set(0, 42);
        _h.StageOnly(2);
        Store.Commit(2, 100, SaveReason.Request);
        Written();
        Assert.Null(Store.UsableManifest(2, 0));
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), unix: 0, tick: false));
        Assert.Equal(1, Value(Store, 0));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), unix: 100, tick: false));
        Assert.Equal(42, Value(Store, 0));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("partial")]
    [InlineData("bad hash")]
    [InlineData("corrupt blob")]
    [InlineData("repaired blob")]
    public void PruningPreservesTheOnlyLoadableFallbackOfAGameBackup(string damage)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FiveBundles(13);
        _h.Save(1);
        Set(0, 20);
        _h.Save(2);
        var first = Confirmed(1, 1001);
        var second = Confirmed(2, 1002);
        var only = Assert.Single(Store.BlobsOf(first).Except(Store.BlobsOf(second)));
        File.SetLastWriteTimeUtc(only, DateTime.UtcNow.AddDays(-1));
        switch (damage)
        {
            case "absent": File.Delete(second); break;
            case "partial": File.WriteAllText(second, "{}"); break;
            case "bad hash": File.WriteAllText(second, "{\"bundles\":{\"world/mod-0\":{\"sha256\":\"bad\"}}}"); break;
            case "repaired blob":
            case "corrupt blob":
                var blob = Assert.Single(Store.BlobsOf(second).Except(Store.BlobsOf(first)));
                File.WriteAllBytes(blob, new byte[new FileInfo(blob).Length]);
                break;
        }
        FakeSavesTable.WriteWorldHeader(Path.Combine(Path.GetDirectoryName(file)!, "backup", "world0.ksd.backup-3"), world, 2, 1002);
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(13, Value(Store, 0));
        for (uint gen = 3; gen <= 41; gen++)
        {
            // Recreating precisely the original bytes repairs the bad blob. Keep all
            // other writes distinct so that the fallback really is the only good copy.
            Set(0, damage == "repaired blob" && gen == 20 ? 20 : 100 + (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        if (damage == "repaired blob")
        {
            Assert.False(File.Exists(first));
            Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
            Assert.Equal(20, Value(Store, 0));
            return;
        }
        Assert.True(File.Exists(first), "pruning lost the only readable generation for the backup");
        Assert.True(File.Exists(only));
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(13, Value(Store, 0));
    }

    [Fact]
    public void PruningOneSteamAccountRespectsAnotherAccountsWorldAndBackups()
    {
        using var native = new FakeSavesTable(hosted: true);
        var world = Guid.NewGuid();
        OpenFolder(_h.Root, world.ToString());
        var users = Path.Combine(Temp("steam"), "userdata");
        var first = Path.Combine(users, "1", "1203620", "remote");
        var second = Path.Combine(users, "2", "1203620", "remote");
        var local = new DirectoryInfo(Temp("other-backend"));
        HostedSaveFolders.OtherRoots = () => [local];
        FakeSavesTable.WriteWorldHeader(Path.Combine(local.FullName, "world0.ksd"), world, 4, 1004);
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = first;
        FakeSavesTable.WriteWorldHeader(Path.Combine(second, "world0.ksd"), world, 2, 1002);
        FakeSavesTable.WriteWorldHeader(Path.Combine(second, "backup", "world0.ksd.backup-3"), world, 1, 1001);
        FiveBundles(1);
        for (uint gen = 1; gen <= 41; gen++)
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.True(File.Exists(Confirmed(1, 1001)));
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.False(File.Exists(Confirmed(3, 1003)));
        Assert.True(File.Exists(Confirmed(4, 1004)));
        Store.CloseWorld();
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = second;
        OpenFolder(_h.Root, world.ToString());
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(2, Value(Store, 0));
    }

    [Fact]
    public void PruningRechecksARotatedBackupBeforeReclaimingASave()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        var backup = Path.Combine(Path.GetDirectoryName(file)!, "backup", "world0.ksd.backup-3");
        FakeSavesTable.WriteWorldHeader(backup, world, 1, 1001);
        var stamp = File.GetLastWriteTimeUtc(backup);
        FiveBundles(1);
        for (uint gen = 1; gen <= 41; gen++)
        {
            if (gen == 32)
            {
                FakeSavesTable.WriteWorldHeader(backup, world, 2, 1002);
                File.SetLastWriteTimeUtc(backup, stamp);
            }
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(2, Value(Store, 0));
        Assert.False(File.Exists(Confirmed(1, 1001)));
    }

    [Fact]
    public void ABackupRequiresEvidenceOfStagingInThisSession()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 2, 1002);
        FiveBundles(1);
        _h.Save(1);
        Set(0, 42);
        _h.Save(2);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        // During a deferred read, Stage and Commit both return early. The file can
        // still match an earlier timeline down to the second.
        typeof(WorldStore).GetField("_deferred", Hidden)!.SetValue(Store, (1u, 1001u));
        Store.Stage(2, SaveReason.Backup, false);
        Store.Commit(2, 1002, SaveReason.Backup);
        Assert.Throws<InvalidOperationException>(() => SavesBackups.Create("stale", 2, 1002, SaveReason.Backup));
        Assert.Empty(SavesBackups.List());
    }

    [Fact]
    public void AStagingChecksSameLengthBlobsEvenBeforeALoadReportsDamage()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        _h.Save(1);
        var blob = Store.BlobsOf(Confirmed(1, 1001)).First();
        var bytes = File.ReadAllBytes(blob);
        var stamp = File.GetLastWriteTimeUtc(blob);
        File.WriteAllBytes(blob, new byte[bytes.Length]);
        File.SetLastWriteTimeUtc(blob, stamp);
        _h.Save(2);
        Assert.Equal(bytes, File.ReadAllBytes(blob));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
    }

    [Theory]
    [InlineData("entity/test", """{"entities":[{"pos":[0,null,2],"keys":{}}]}""")]
    [InlineData("entity/test", """{"entities":[{"pos":[0,1,2],"template":"broken","keys":{}}]}""")]
    [InlineData("instances/test", """{"holders":[{"holder":{"kind":"character"},"records":[]}]}""")]
    [InlineData("instances/test", """{"holders":[{"holder":{"kind":"world","template":"00000000-0000-0000-0000-000000000001","pos":[1,2,3]},"records":[],"witness":42}]}""")]
    [InlineData("instances/test", """{"holders":[{"holder":{"kind":"world","template":"00000000-0000-0000-0000-000000000001","pos":[1,2,3]},"records":[{"slot":1,"rec":[1,1,0,0,0,0,0,0,0,0,0,0],"seen":"bad","keys":{}}]}]}""")]
    [InlineData("world/test", """{"format":2,"keys":{}}""")]
    [InlineData("instances/test", """{"holders":[{"holder":{"kind":"world","template":"00000000-0000-0000-0000-000000000001","pos":[1]},"records":[]}]}""")]
    [InlineData("instances/test", """{"holders":[{"holder":{"kind":"world","template":"00000000-0000-0000-0000-000000000001","pos":[0,1,2]},"records":[{"slot":1,"rec":[0],"keys":{}}]}]}""")]
    public void ATruncatedRecordCannotDisplaceAnOlderCompleteGeneration(string scope, string json)
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        _h.Save(1);
        Set(0, 42);
        _h.Save(2);
        var path = Confirmed(2, 1002);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path))!;
        var data = System.Text.Encoding.UTF8.GetBytes(json);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        manifest["bundles"]![scope] = new System.Text.Json.Nodes.JsonObject { ["sha256"] = hash, ["size"] = data.Length };
        Directory.CreateDirectory(Path.GetDirectoryName(Store.BlobPath(hash))!);
        File.WriteAllBytes(Store.BlobPath(hash), data);
        File.WriteAllText(path, manifest.ToJsonString());
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
        Assert.Null(Store.UsableManifest(2, 1002));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpaqueModValueCannotRollBackAnotherModsSave(bool deep)
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        _h.Save(1);
        Set(0, 42);
        // JsonDocument is a supported mod value. Its property names belong to the mod,
        // and the serializer's depth limit applies before Kiln wraps it in a bundle.
        var json = deep ? new string('[', 64) + "1" + new string(']', 64) : """{"data":[{"x":1,"x":2}]}""";
        using var payload = System.Text.Json.JsonDocument.Parse(json);
        TestMods.As(_h.Mod, () => WorldData.Set("state", payload));
        _h.Save(2);
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(42, Value(Store, 0));
        Assert.Equal(json, Store.FindBundle("world/" + _h.Mod.Info.Id)!.Keys["state"].Json);
        _h.Save(3);
        Assert.Equal(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld(), tick: false));
        Assert.Equal(json, Store.FindBundle("world/" + _h.Mod.Info.Id)!.Keys["state"].Json);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("scope")]
    [InlineData("duplicate key")]
    [InlineData("missing keys")]
    public void AValidHashCannotHideAnIncompleteOrSwappedBundle(string damage)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 2, 1002);
        FiveBundles(1);
        _h.Save(1);
        Set(0, 42);
        _h.Save(2);
        var path = Confirmed(2, 1002);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path))!;
        var list = manifest["bundles"]!;
        var entry = list["world/mod-0"]!;
        if (damage == "size") entry["size"] = 0;
        else if (damage == "scope") list["world/mod-0"] = list["world/mod-1"]!.DeepClone();
        else
        {
            var data = System.Text.Encoding.UTF8.GetBytes(damage == "duplicate key"
                ? """{"scope":"world/mod-0","keys":{"state":{},"state":{}}}"""
                : """{"scope":"world/mod-0","format":1}""");
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
            entry["sha256"] = hash;
            entry["size"] = data.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(Store.BlobPath(hash))!);
            File.WriteAllBytes(Store.BlobPath(hash), data);
        }
        File.WriteAllText(path, manifest.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => SavesBackups.Create("damaged", 2, 1002, SaveReason.Backup));
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
    }

    /// <summary>A backup that fails after its copy began (here the finished folder cannot take its name: a file is in
    /// the way) leaves no scratch copy of the world behind: nothing ever deleted one, each a whole world kept for good.
    /// The next backup still works.</summary>
    [Fact]
    public void A_backup_that_fails_part_way_leaves_no_scratch_copy()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(17);
        _h.Save(1);
        var backups = FakeSavesTable.Paths[SavesNative.PathBackups];
        Directory.CreateDirectory(backups);
        var now = DateTimeOffset.UtcNow;
        for (var s = -2; s <= 30; s++)
            File.WriteAllText(Path.Combine(backups, $"{now.AddSeconds(s):yyyyMMdd-HHmmss}-blocked"), "in the way");
        Assert.ThrowsAny<IOException>(() => SavesBackups.Create("blocked", 1, 1001, SaveReason.Backup));
        Assert.Empty(Directory.GetDirectories(backups, "_*.partial"));
        Assert.Equal("good", SavesBackups.Create("good", 1, 1001, SaveReason.Backup).Name);
    }

    /// <summary>A scratch copy a crash left (the process died mid-backup) goes at the next backup, once it is ten minutes
    /// old; a younger one (another backup may still be writing it) and a folder that only looks like one stay.</summary>
    [Fact]
    public void The_next_backup_clears_scratch_copies_a_crash_left()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(17);
        _h.Save(1);
        var backups = FakeSavesTable.Paths[SavesNative.PathBackups];
        string Scratch(string folder, TimeSpan age, bool marked = true)
        {
            var d = Path.Combine(backups, folder);
            Directory.CreateDirectory(Path.Combine(d, "savegame"));
            File.WriteAllText(Path.Combine(d, "savegame", "w"), "a world");
            if (marked)
            {
                var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("a world"u8));
                File.WriteAllText(Path.Combine(d, ".kiln-copy"), $"{folder}\n{hash} savegame/w\n");
            }
            Directory.SetLastWriteTimeUtc(d, DateTime.UtcNow - age);
            return d;
        }
        var old = Scratch($"_{Guid.NewGuid():N}.partial", TimeSpan.FromHours(1));
        var young = Scratch($"_{Guid.NewGuid():N}.partial", TimeSpan.FromMinutes(1));
        var lookalike = Scratch("_mine.partial", TimeSpan.FromHours(1));
        var mine = Scratch($"_{Guid.NewGuid():N}.partial", TimeSpan.FromHours(1), marked: false);
        var edited = Scratch($"_{Guid.NewGuid():N}.partial", TimeSpan.FromHours(1));
        File.WriteAllText(Path.Combine(edited, "savegame", "w"), "my own world");
        var finished = Scratch($"_{Guid.NewGuid():N}.partial", TimeSpan.FromHours(1));
        File.WriteAllText(Path.Combine(finished, "backup.json"), "{}");
        Directory.SetLastWriteTimeUtc(finished, DateTime.UtcNow.AddHours(-1));
        var writing = Scratch($"_{Guid.NewGuid():N}.partial", TimeSpan.FromHours(1));
        using var writer = File.Open(Path.Combine(writing, ".kiln-copy"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        SavesBackups.Create("next", 1, 1001, SaveReason.Backup);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(young));
        Assert.True(Directory.Exists(lookalike));
        Assert.True(File.Exists(Path.Combine(mine, "savegame", "w")));
        Assert.True(File.Exists(Path.Combine(finished, "savegame", "w")));
        Assert.True(File.Exists(Path.Combine(writing, "savegame", "w")));
        Assert.Equal("my own world", File.ReadAllText(Path.Combine(edited, "savegame", "w")));
    }

    // R6 (the R3a review 2 note on Backups.cs:263; DECISIONS "Late calls R6", rule (b)): code of a mod that already unloaded
    // (its own thread, a timer, an await) and code Kiln runs for it as it unloads (the retired instance on the thread) get
    // RestoreOnNextStart's checks and their throws, as 0.2.0-dev.33.23 made them for each, then stage nothing, logged once:
    // the answer is the backup that would have been restored, and the staged restore stays as it was. 33.23 staged it.
    [Fact]
    public void A_late_or_retired_instances_restore_request_gets_the_checks_and_stages_nothing()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(17);
        _h.Save(1);
        SavesBackups.Create("good", 1, 1001, SaveReason.Backup);
        var old = TestMods.Create("late-restorer");
        var thrown = new List<string>();
        var answers = new List<string>();
        TestKit.LateCalls.LateCall(old, () =>
        {
            try { SavesBackups.StageRestore("missing"); }
            catch (ArgumentException e) { lock (thrown) thrown.Add(e.Message); }
            var b = SavesBackups.StageRestore("good");
            lock (answers) answers.Add(b.Name);
        }, () => SavesBackups.PendingRestore());
        Assert.Equal(3, thrown.Count);  // every shape: 33.23 made these checks for each
        Assert.All(thrown, m => Assert.StartsWith("no backup 'missing'", m));
        Assert.Equal(["good", "good", "good"], answers);
        Assert.Null(SavesBackups.PendingRestore());
        Assert.Equal(1u, SavesBackups.StageRestore("good").Revision);  // Kiln's own call still stages it (Saves.RestoreOnNextStart is StageRestore)
        Assert.NotNull(SavesBackups.PendingRestore());
        Assert.True(SavesBackups.CancelRestore());
    }

    [Theory]
    [InlineData("world name")]
    [InlineData("folder name")]
    [InlineData("missing format")]
    [InlineData("missing time")]
    [InlineData("missing count")]
    [InlineData("extra world")]
    [InlineData("indexed extra")]
    [InlineData("duplicate row")]
    [InlineData("incomplete row")]
    public void APartialIndexDoesNotReplaceThePendingRestore(string damage)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(17);
        _h.Save(1);
        var good = SavesBackups.Create("good", 1, 1001, SaveReason.Backup);
        SavesBackups.StageRestore("good");
        var bad = SavesBackups.Create("bad", 1, 1001, SaveReason.Backup);
        var index = Path.Combine(bad.Directory, "backup.json");
        var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(index))!.AsObject();
        var rows = doc["files"]!.AsArray();
        var save = Path.Combine(bad.Directory, "savegame", "world0.ksd");
        switch (damage)
        {
            case "world name":
                File.Move(save, Path.Combine(bad.Directory, "savegame", "other.ksd"));
                doc["saveFiles"]![0] = "other.ksd";
                rows[0]!["path"] = "savegame/other.ksd";
                break;
            case "folder name": break;
            case "missing format": doc.Remove("format"); break;
            case "missing time": doc.Remove("worldUnix"); break;
            case "missing count": doc.Remove("dataBundles"); break;
            case "extra world": File.Copy(save, Path.Combine(bad.Directory, "savegame", "world1.ksd")); break;
            case "indexed extra":
                var rel = $"worlds/{world}/unexpected.json";
                File.Copy(save, Path.Combine(bad.Directory, rel));
                var row = rows[0]!.DeepClone();
                row["path"] = rel;
                rows.Add(row);
                doc["bytes"] = bad.Bytes + new FileInfo(save).Length;
                break;
            case "duplicate row": rows.Add(rows[0]!.DeepClone()); break;
            case "incomplete row": rows[0] = null; break;
        }
        File.WriteAllText(index, doc.ToJsonString());
        if (damage == "folder name") Directory.Move(bad.Directory, bad.Directory + " imported");
        Assert.Throws<InvalidDataException>(() => SavesBackups.StageRestore("bad"));
        Assert.Equal(Path.GetFileName(good.Directory), SavesBackups.PendingRestore());
    }

    [Theory]
    [InlineData("close")]
    [InlineData("failed")]
    [InlineData("timeout")]
    public async Task ABackupCannotFollowTheHostIntoAnotherWorld(string ending)
    {
        using var native = new FakeSavesTable(hosted: true, requests: true);
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        var save = SavesRuntime.Request(SaveReason.Request);
        var backup = SavesRuntime.Backup("first");
        Assert.False(save.IsCompleted);
        Assert.False(backup.IsCompleted);
        if (ending == "close") SavesRuntime.LabCloseWorld();
        else
        {
            var ev = new SavesNative.Event { Kind = SavesNative.EvFailed, Seq = 12, Reason = (uint)SaveReason.Request,
                Flags = ending == "timeout" ? SavesNative.FlagTimeout : 0, SaveSeq = ending == "timeout" ? 0ul : 11ul };
            typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [ev]);
        }
        Assert.True(save.IsCompletedSuccessfully);
        Assert.False((await save).Success);
        Assert.True(backup.IsFaulted);
        Assert.IsType<InvalidOperationException>(backup.Exception!.InnerException);
        Assert.Empty(SavesBackups.List());
    }

    [Fact]
    public void RetentionCountsDistinctRevisionsEvenWhenTheClockRepeats()
    {
        using var native = new FakeSavesTable();
        BackupSetup();
        FiveBundles(1);
        _h.Save(1);
        var first = Confirmed(1, 1001);
        for (uint time = 100; time < 140; ++time)
            File.WriteAllText(Confirmed(2, time), """{"bundles":{}}""");
        typeof(WorldStore).GetField("_commits", Hidden)!.SetValue(Store, 10);
        _h.WriteCurrentWorld(3);
        _h.Save(3);
        Assert.True(File.Exists(first));
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
    }

    [Fact]
    public void APreparationFailureCannotPromoteTheSupersededStaging()
    {
        var files = new SidecarFiles(() => false);
        SaveWriter.StageJob Stage() => new()
        {
            Root = _h.Root, WorldId = Store.WorldId, Epoch = Store.Session, Gen = 2, Reason = SaveReason.Request,
            Late = false, Snapshot = true, Bundles = [], CreatedUnixMs = 1, Kiln = "test",
        };
        files.Run(Stage());
        var next = Stage();
        next.PrepareBundles = () => throw new InvalidDataException("cannot encode instances");
        Assert.Throws<InvalidDataException>(() => files.Run(next));
        files.Run(new SaveWriter.CommitJob
        {
            Root = _h.Root, WorldId = Store.WorldId, Epoch = Store.Session, Rev = 2, Unix = 1002, Reason = SaveReason.Request,
            Prune = false,
        });
        Assert.False(File.Exists(Confirmed(2, 1002)));
        Assert.True(files.Failed(_h.Root, 2));
    }

    [Fact]
    public void AnAlteredDisplacedCopyIsNotLoaded()
    {
        FiveBundles(1);
        _h.Save(1);
        Set(0, 22);
        _h.Save(2);
        var path = Confirmed(2, 1002);
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var displaced = path[..^5] + ".saved-" + hash + ".json";
        File.Move(path, displaced);
        Assert.Equal(DataMatch.Staged, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        File.WriteAllText(displaced, """{"bundles":{}}""");
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"backup\":123}")]
    [InlineData("{\"backup\":\"first\",\"backup\":\"second\"}")]
    public void PartialRestoreRequestsCannotBreakTheStatusRead(string text)
    {
        using var native = new FakeSavesTable();
        BackupSetup();
        File.WriteAllText(Path.Combine(FakeSavesTable.Paths[SavesNative.PathBackups], "restore.json"), text);
        Assert.Null(SavesBackups.PendingRestore());
    }

    [Fact]
    public void ABackupChecksCharacterUploadsAndTheirNamesBeforePublicationAndRestore()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        var characters = new ServerCharacterStore(_h.Root, byAccount: true);
        var key = new CharacterKey(1, Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 2; ++i)
            characters.Write(key, "test", "fresh", 1, now, now, 1, 1, [1, 2, 3]);
        var good = SavesBackups.Create("good", 1, 1001, SaveReason.Backup);
        SavesBackups.StageRestore("good");
        var bad = SavesBackups.Create("bad", 1, 1001, SaveReason.Backup);
        var path = characters.FileName(key);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => SavesBackups.Create("corrupt", 1, 1001, SaveReason.Backup));
        Assert.Equal(2, SavesBackups.List().Count);
        // An importer can hash a damaged copy or file a valid upload under the wrong account.
        var index = Path.Combine(bad.Directory, "backup.json");
        var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(index))!;
        var row = doc["files"]!.AsArray().Single(r => r!["path"]!.GetValue<string>().EndsWith(".ksc.1"))!;
        var from = row["path"]!.GetValue<string>();
        var to = from.Replace("0001.ksc", "0002.ksc");
        File.Move(Path.Combine(bad.Directory, from), Path.Combine(bad.Directory, to));
        row["path"] = to;
        File.WriteAllText(index, doc.ToJsonString());
        Assert.Throws<InvalidDataException>(() => SavesBackups.StageRestore("bad"));
        Assert.Equal(Path.GetFileName(good.Directory), SavesBackups.PendingRestore());
    }

    [Fact]
    public void ABackupCannotSilentlySkipAnUnreadableCharacterStore()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        File.WriteAllText(Path.Combine(_h.Root, ServerCharacterStore.Folder), "not a directory");
        Assert.ThrowsAny<IOException>(() => SavesBackups.Create("missing", 1, 1001, SaveReason.Backup));
        Assert.Empty(SavesBackups.List());
    }

    [Fact]
    public void AFailedReplayCannotBackUpThePreviousConfirmation()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        Set(0, 42);
        _h.StageOnly(1);
        Written();
        WorldStore.IoHook = op => { if (op == "rename") throw new IOException("cannot publish confirmation"); };
        Store.Commit(1, 1001, SaveReason.Backup);
        Written();
        WorldStore.IoHook = _hook;
        var info = SavesBackups.Create("replay", 1, 1001, SaveReason.Backup);
        var restored = StartOn(Path.Combine(info.Directory, "worlds", world.ToString()), 1, world.ToString());
        Assert.Equal(42, Value(restored, 0));
        Assert.Equal(DataMatch.Staged, restored.Match);
    }

    [Fact]
    public void ACompletedBackupNamedPartialCanBeListedAndRestored()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(17);
        _h.Save(1);
        var backup = SavesBackups.Create("restore.partial", 1, 1001, SaveReason.Backup);
        Assert.Equal(backup, Assert.Single(SavesBackups.List()));
        Assert.Equal(backup, SavesBackups.StageRestore("restore.partial"));
    }

    [Theory]
    [InlineData("world")]
    [InlineData("manifest")]
    [InlineData("blob")]
    [InlineData("extra")]
    [InlineData("missing")]
    public void APartialRestoreCannotReplaceAnAlreadyStagedGoodBackup(string damage)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(17);
        _h.Save(1);
        var good = SavesBackups.Create("good", 1, 1001, SaveReason.Backup);
        SavesBackups.StageRestore("good");
        var bad = SavesBackups.Create("damaged", 1, 1001, SaveReason.Backup);
        var copy = Path.Combine(bad.Directory, "worlds", world.ToString());
        var manifest = Directory.GetFiles(Path.Combine(copy, "manifests")).Single();
        switch (damage)
        {
            case "world": File.AppendAllText(Path.Combine(bad.Directory, "savegame", "world0.ksd"), "short"); break;
            case "manifest": File.WriteAllText(manifest, "{}"); break;
            case "blob": File.WriteAllText(Directory.GetFiles(Path.Combine(copy, "blobs"), "*.json", SearchOption.AllDirectories)[0], "{}"); break;
            case "extra": File.Copy(manifest, Path.Combine(copy, "manifests", "0000000010.pending.json")); break;
            case "missing": File.Delete(manifest); break;
        }
        Assert.Throws<InvalidDataException>(() => SavesBackups.StageRestore("damaged"));
        Assert.Equal(Path.GetFileName(good.Directory), SavesBackups.PendingRestore());
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(17, Value(Store, 0));
    }

    [Fact]
    public void RestagingAfterRollbackKeepsTheOnlyPendingGenerationOfABackup()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        Set(0, 22);
        _h.StageOnly(2);
        Written(); // crash after world write but before confirmation
        var oldBlob = Assert.Single(Store.BlobsOf(Pending(2)).Except(Store.BlobsOf(Confirmed(1, 1001))));
        File.SetLastWriteTimeUtc(oldBlob, DateTime.UtcNow.AddDays(-1));
        FakeSavesTable.WriteWorldHeader(Path.Combine(Path.GetDirectoryName(file)!, "backup", "world0.ksd.backup-1"), world, 2, 777);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        for (uint gen = 2; gen <= 41; gen++)
        {
            Set(0, 100 + (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.True(File.Exists(oldBlob));
        Assert.Equal(DataMatch.Staged, _h.Restart(2, new FakeInstanceWorld(), unix: 777, tick: false));
        Assert.Equal(22, Value(Store, 0));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1002u)]
    public void ReusingAConfirmationNameDoesNotDestroyTheEarlierCopy(uint time)
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FiveBundles(1);
        _h.Save(1);
        Set(0, 22);
        _h.StageOnly(2);
        Store.Commit(2, time, SaveReason.Request);
        Written();
        var before = File.ReadAllBytes(Confirmed(2, time));
        var oldBlob = Assert.Single(Store.BlobsOf(Confirmed(2, time)).Except(Store.BlobsOf(Confirmed(1, 1001))));
        File.SetLastWriteTimeUtc(oldBlob, DateTime.UtcNow.AddDays(-1));
        FakeSavesTable.WriteWorldHeader(Path.Combine(Path.GetDirectoryName(file)!, "backup", "world0.ksd.backup-1"), world, 2, 1002);
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Set(0, 42);
        _h.StageOnly(2);
        Store.Commit(2, time, SaveReason.Request);
        Written();
        for (uint gen = 3; gen <= 41; gen++)
        {
            Set(0, 100 + (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.True(File.Exists(oldBlob));
        Assert.Contains(Directory.GetFiles(Path.Combine(_h.Root, "manifests")), p => File.ReadAllBytes(p).SequenceEqual(before));
        Assert.Equal(time == 0 ? DataMatch.Staged : DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(42, Value(Store, 0));
    }

    [Fact]
    public void PruningRechecksCachedReferencesBeforeDeletingAnAgedBlob()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FakeSavesTable.WriteWorldHeader(Path.Combine(Path.GetDirectoryName(file)!, "backup", "world0.ksd.backup-1"), world, 1, 1001);
        FiveBundles(1);
        _h.WriteCurrentWorld(1);
        _h.Save(1); // warm both caches
        var first = Confirmed(1, 1001);
        var stamp = File.GetLastWriteTimeUtc(first);
        Set(0, 9);
        _h.Save(2);
        var second = Confirmed(2, 1002);
        var old = Assert.Single(Store.BlobsOf(first).Except(Store.BlobsOf(second)));
        var replacement = Assert.Single(Store.BlobsOf(second).Except(Store.BlobsOf(first)));
        var text = File.ReadAllText(first);
        File.WriteAllText(first, text.Replace(Path.GetFileNameWithoutExtension(old), Path.GetFileNameWithoutExtension(replacement)));
        File.SetLastWriteTimeUtc(first, stamp);
        File.Delete(second);
        File.SetLastWriteTimeUtc(replacement, DateTime.UtcNow.AddDays(-1));
        for (uint gen = 3; gen <= 11; gen++)
        {
            Set(0, 100 + (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.True(File.Exists(replacement));
        Assert.Equal(DataMatch.Exact, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(9, Value(Store, 0));
    }

    [Fact]
    public void ACrashBetweenAnyTwoPruneDeletesPreservesBothTheCurrentAndFallbackSaves()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FiveBundles(1);
        for (uint gen = 1; gen <= 40; gen++)
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        FakeSavesTable.WriteWorldHeader(Path.Combine(Path.GetDirectoryName(file)!, "backup", "world0.ksd.backup-1"), world, 4, 1004);
        File.Delete(Confirmed(4, 1004)); // revision 3 is the only usable fallback after revision 2 ages out
        var orphan = Assert.Single(Store.BlobsOf(Confirmed(2, 1002)).Except(Store.BlobsOf(Confirmed(3, 1003))));
        var live = Assert.Single(Store.BlobsOf(Confirmed(3, 1003)).Except(Store.BlobsOf(Confirmed(2, 1002))));
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(live, DateTime.UtcNow.AddDays(-1));
        var crashes = new List<string>();
        Set(0, 41);
        _h.WriteCurrentWorld(41);
        WorldStore.IoHook = op =>
        {
            if (op == "delete") crashes.Add(CopyAsACrashLeavesIt());
        };
        _h.Save(41);
        WorldStore.IoHook = _hook;
        Assert.True(crashes.Count >= 3); // pending, retired manifest, orphan
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(Confirmed(2, 1002)));
        foreach (var folder in crashes.Append(_h.Root))
        {
            var current = StartOn(folder, 41, world.ToString());
            Assert.Equal(DataMatch.Exact, current.Match);
            Assert.Equal(41, Value(current, 0));
            var prior = StartOn(folder, 4, world.ToString());
            Assert.Equal(DataMatch.Older, prior.Match);
            Assert.Equal(3, Value(prior, 0));
        }
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"bundles\":{},\"revision\":55}")]
    [InlineData("corrupt blob")]
    public void ADelayedConfirmationCannotPromoteADamagedPendingFile(string damage)
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        for (uint gen = 1; gen <= 5; gen++) _h.StageOnly(gen);
        Written(); // generation 1 is on disk only
        if (damage == "corrupt blob") File.WriteAllText(Store.BlobsOf(Pending(1)).First(), "{}");
        else File.WriteAllText(Pending(1), damage);
        Store.Commit(1, 1001, SaveReason.Request);
        Written();
        Assert.False(File.Exists(Confirmed(1, 1001)));
        Assert.True(File.Exists(Pending(1)));
    }
    [Fact]
    public void SavingKnownGoodBytesAgainRepairsAnEarlierCorruptBlob()
    {
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        FiveBundles(1);
        _h.Save(1);
        Set(0, 42);
        _h.Save(2);
        var path = Assert.Single(Store.BlobsOf(Confirmed(2, 1002)).Except(Store.BlobsOf(Confirmed(1, 1001))));
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, new byte[bytes.Length]);
        Assert.Equal(DataMatch.Older, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(1, Value(Store, 0));
        Set(0, 42);
        FakeSavesTable.WriteWorldHeader(file, world, 3, 1003);
        _h.Save(3);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld(), tick: false));
        Assert.Equal(42, Value(Store, 0));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(42, Value(Store, 0));
    }
    [Fact]
    public void AHostSwitchingWorldsAndBackPrunesOnlyTheActiveWorldsRetiredSaves()
    {
        using var native = new FakeSavesTable(hosted: true);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var root = FakeSavesTable.Paths[SavesNative.PathData] = Temp("worlds");
        var saves = FakeSavesTable.Paths[SavesNative.PathSaveDir] = Temp("savegame");
        var backup = Path.Combine(saves, "backup", "world0.ksd.backup-1");
        void Switch(Guid world, uint gen)
        {
            Store.CloseWorld();
            FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "world0.ksd"), world, gen, 1000 + gen);
            Store.OnWorldLoaded(world.ToString(), gen, 1000 + gen, false);
            Assert.Equal(Path.Combine(root, world.ToString()), Store.Root);
        }
        Switch(a, 1);
        FiveBundles(42);
        _h.Save(1);
        FakeSavesTable.WriteWorldHeader(backup, a, 1, 1001);
        Switch(b, 1);
        Assert.Equal(DataMatch.None, Store.Match);
        FiveBundles(17);
        _h.Save(1);
        Switch(a, 1);
        Assert.Equal(42, Value(Store, 0));
        for (uint gen = 2; gen <= 42; gen++)
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.False(File.Exists(WorldStore.CommittedPath(Store.Root!, 2, 1002)));
        Switch(b, 1);
        Assert.Equal(DataMatch.Exact, Store.Match);
        Assert.Equal(17, Value(Store, 0));
        Switch(a, 1);
        Assert.Equal(DataMatch.Exact, Store.Match);
        Assert.Equal(42, Value(Store, 0));
    }
    [Fact]
    public void AnIncompleteConfirmationCannotHideThePendingGeneration()
    {
        using var native = new FakeSavesTable();
        FiveBundles(7);
        _h.StageOnly(1);
        Written();
        var confirmation = Confirmed(1, 1001);
        File.WriteAllText(confirmation, "{\"bundles\":{\"world/mod-0\":{\"sha256\":\"a\"}}}");
        Assert.Equal(Pending(1), Store.UsableManifest(1, 1001));
        Assert.Equal(DataMatch.Staged, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(7, Value(Store, 0));

        File.WriteAllText(confirmation, "{}");
        Assert.Equal(Pending(1), Store.UsableManifest(1, 1001));
        Assert.Equal(DataMatch.Staged, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(7, Value(Store, 0));
    }

    [Fact]
    public void ABackupNeverBorrowsADatedConfirmationFromAnotherTimeline()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        _h.Save(1);
        Assert.Null(Store.UsableManifest(1, 2001));
        Set(0, 2);
        _h.StageOnly(1);
        Written();
        Assert.Equal(Pending(1), Store.UsableManifest(1, 2001));
        Assert.Equal(Confirmed(1, 1001), Store.UsableManifest(1, 1001));
        Assert.Equal(DataMatch.Staged, _h.Restart(1, new FakeInstanceWorld(), unix: 2001, tick: false));
        Assert.Equal(2, Value(Store, 0));
    }

    [Fact]
    public void AnUndatedConfirmationStillLoadsAfterTheBackupRegainsItsTimestamp()
    {
        using var native = new FakeSavesTable();
        var world = Guid.NewGuid();
        OpenFolder(_h.Root, world.ToString());
        FiveBundles(1);
        _h.Save(1);
        Set(0, 2);
        _h.StageOnly(2);
        Store.Commit(2, 0, SaveReason.Autosave); // the account folder is not yet known
        Written();
        var undated = Confirmed(2, 0);
        Assert.True(File.Exists(undated));

        // Rotate it out of the newest 30. Only the game's backup now names generation 2.
        var saves = Temp("resolved");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", "world0.ksd.backup-9"), world, 2, 1002);
        for (uint gen = 3; gen <= 41; gen++)
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.False(File.Exists(Confirmed(1, 1001)));
        Assert.Equal(undated, Store.UsableManifest(2, 1002));
        Assert.Equal(DataMatch.Staged, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(2, Value(Store, 0));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("other world")]
    [InlineData("stale revision")]
    [InlineData("wrong timestamp")]
    [InlineData("backup unavailable")]
    [InlineData("short header")]
    [InlineData("undated backup")]
    public void PruningWaitsForTheSaveFolderAndRetriesWithoutLosingBackupData(string problem)
    {
        using var native = new FakeSavesTable();
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var saves = Temp("savegame");
        var live = Path.Combine(saves, "world0.ksd");
        var backup = Path.Combine(saves, "backup", "world0.ksd.backup-9");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        FakeSavesTable.WriteWorldHeader(live, world, 1, 1001);
        FakeSavesTable.WriteWorldHeader(backup, world, 1, 1001);
        FiveBundles(1);
        _h.Save(1);
        Set(0, 100);
        _h.Save(2);
        var kept = Confirmed(1, 1001);
        var unused = Confirmed(2, 1002);
        var blob = Assert.Single(Store.BlobsOf(kept).Except(Store.BlobsOf(unused)));
        File.SetLastWriteTimeUtc(blob, DateTime.UtcNow - WorldStore.OrphanAge - TimeSpan.FromHours(1));
        for (uint gen = 3; gen <= 40; gen++)
            File.WriteAllText(Confirmed(gen, 1000 + gen), "{\"bundles\":{}}");
        File.Move(Confirmed(3, 1003), Confirmed(3, 0));
        FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", "world0.ksd.backup-8"), world, 3, 1003);
        File.Move(Confirmed(4, 1004), Pending(4));
        FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", "world0.ksd.backup-7"), world, 4, 1004);
        typeof(WorldStore).GetField("_commits", Hidden)!.SetValue(Store, 40);

        var suspect = Temp("unresolved");
        FakeSavesTable.WriteWorldHeader(Path.Combine(suspect, "world0.ksd"), problem == "other world" ? Guid.NewGuid() : world,
            problem == "stale revision" ? 40u : 41u, 1041);
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = suspect;
        switch (problem)
        {
            case "unknown": FakeSavesTable.Paths.Remove(SavesNative.PathSaveDir); break;
            case "missing": Directory.Delete(suspect, recursive: true); break;
            case "backup unavailable": File.WriteAllText(Path.Combine(suspect, "backup"), ""); break;
            case "short header":
                Directory.CreateDirectory(Path.Combine(suspect, "backup"));
                File.WriteAllText(Path.Combine(suspect, "backup", Path.GetFileName(backup)), "SV2C");
                break;
            case "undated backup":
                FakeSavesTable.WriteWorldHeader(Path.Combine(suspect, "backup", Path.GetFileName(backup)), world, 1, 0);
                break;
        }
        _h.StageOnly(41);
        var unix = problem == "wrong timestamp" ? 2041u : 0u;
        Store.Commit(41, unix, SaveReason.Autosave);
        Written();
        Assert.True(File.Exists(Confirmed(41, unix)));
        Assert.True(File.Exists(kept), "lost the backup manifest while the folder was unresolved");
        Assert.True(File.Exists(blob), "lost the blob needed only by the backup");
        Assert.True(File.Exists(unused));

        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        FakeSavesTable.WriteWorldHeader(live, world, 42, 1042);
        _h.Save(42); // off schedule, only a deferred pruning runs
        Assert.False(File.Exists(unused));
        Assert.Equal(kept, Store.UsableManifest(1, 1001));
        Assert.Equal(Confirmed(3, 0), Store.UsableManifest(3, 1003));
        Assert.Equal(Pending(4), Store.UsableManifest(4, 1004));
        Assert.True(File.Exists(blob));
    }

    [Fact]
    public void AResumedPruningStillKeepsTheGenerationsOfTheGamesBackups()
    {
        // Review 1, finding 1: a pruning that stopped for a staging ran again at the next confirmation without the save
        // folder, so it no longer saw the game's backups and dropped the generation one of them needs.
        using var native = new FakeSavesTable();
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var saves = Temp("savegame");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", "world0.ksd.backup-9"), world, 1, 1001);   // the game's oldest backup
        FiveBundles(1);
        for (uint gen = 1; gen <= 40; gen++)
        {
            Set(0, (int)gen);                                  // every save changes: every confirmation is forced
            _h.WriteCurrentWorld(gen);
            SaveThroughEvents(gen, 100 * gen);
            Written();
        }
        Assert.True(File.Exists(Confirmed(1, 1001)));        // the 1st, 11th, 21st and 31st prunings kept it for the backup
        Set(0, 41);
        Dispatch(SavesNative.EvSaving, 4100, 41);
        Dispatch(SavesNative.EvSnapshot, 4101, 41, saveSeq: 4100);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        _h.WriteCurrentWorld(41);
        var freeze = FreezeAt("list");                         // the 41st confirmation's pruning
        Dispatch(SavesNative.EvWritten, 4102, 41, saveSeq: 4100, unix: 1041);
        freeze.Reached();
        Set(0, 42);
        Dispatch(SavesNative.EvSaving, 4200, 42);              // a staging comes: the pruning stops
        freeze.Release();
        Dispatch(SavesNative.EvSnapshot, 4201, 42, saveSeq: 4200);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        _h.WriteCurrentWorld(42);
        Dispatch(SavesNative.EvWritten, 4202, 42, saveSeq: 4200, unix: 1042);   // its pruning runs again here
        Written();
        Assert.False(File.Exists(Confirmed(2, 1002)));       // it did prune (beyond the newest 30, no backup needs it)
        Assert.True(File.Exists(Confirmed(1, 1001)), "the generation of the game's backup was pruned");
    }

    [Fact]
    public void AReloadRechecksRestoredBackupHeadersEvenWithTheSameSizeAndWriteTime()
    {
        using var native = new FakeSavesTable();
        var world = Guid.NewGuid();
        OpenFolder(_h.Root, world.ToString());
        var saves = Temp("restored");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        var backup = Path.Combine(saves, "backup", "world0.ksd.backup-9");
        FakeSavesTable.WriteWorldHeader(backup, world, 1, 1001);
        var stamp = File.GetLastWriteTimeUtc(backup);
        FiveBundles(1);
        _h.WriteCurrentWorld(1);
        _h.Save(1);
        Set(0, 2);
        _h.WriteCurrentWorld(2);
        _h.Save(2);

        // A restored folder can preserve timestamps across leaving and reopening a hosted world.
        FakeSavesTable.WriteWorldHeader(backup, world, 2, 1002);
        File.SetLastWriteTimeUtc(backup, stamp);
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        for (uint gen = 3; gen <= 42; gen++)
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            _h.Save(gen);
        }
        Assert.True(File.Exists(Confirmed(2, 1002)), "pruning reused the previous session's backup header");
        Assert.False(File.Exists(Confirmed(1, 1001)));
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld(), tick: false));
        Assert.Equal(2, Value(Store, 0));
    }

    [Fact]
    public void APruningReadsOnlyTheSaveFilesAndManifestsThatChangedSinceTheLastOne()
    {
        // Inbox 50 (a hard-disk player, 0.2.0-dev.29.14): every pruning read the header of every world file and backup in
        // the save folder and every kept manifest, "165 read in 18392.0 ms" at the first and 13324.9 ms again at the 11th,
        // on the game's own disk while it streamed the world. A file that did not change since the last pruning is not
        // read again; one that changed is, and its generation is kept as before.
        using var native = new FakeSavesTable();
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var saves = Temp("savegame");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        const int others = 24;                                 // other worlds' backups: read once, never needed here
        for (var i = 0; i < others; i++)
            FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", $"world{i + 1}.ksd.backup-1"), Guid.NewGuid(), 7, (uint)(500 + i));
        FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", "world0.ksd.backup-9"), world, 1, 1001);   // this world's oldest
        FiveBundles(1);
        for (uint gen = 1; gen <= 10; gen++)                   // the 1st confirmation pruned: every header read
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            SaveThroughEvents(gen, 100 * gen);
            Written();
        }
        var reads = 0;
        WorldStore.IoHook = op =>
        {
            if (op == "read") Interlocked.Increment(ref reads);
        };
        Set(0, 11);
        _h.WriteCurrentWorld(11);
        SaveThroughEvents(11, 1100);                           // the 11th prunes again
        Written();
        WorldStore.IoHook = _hook;
        Assert.True(reads < others, $"the 11th confirmation's pruning read {reads} files; the {others + 1} unchanged headers again?");
        Assert.True(File.Exists(Confirmed(1, 1001)), "the generation of the game's backup was pruned");
        // A backup that changes is read again: world1's slot now holds a backup of this world's generation 2.
        FakeSavesTable.WriteWorldHeader(Path.Combine(saves, "backup", "world1.ksd.backup-1"), world, 2, 1002);
        File.SetLastWriteTimeUtc(Path.Combine(saves, "backup", "world1.ksd.backup-1"), DateTime.UtcNow.AddMinutes(1));
        for (uint gen = 12; gen <= 41; gen++)                  // prunings at the 21st, 31st and 41st: 2 is beyond the newest 30
        {
            Set(0, (int)gen);
            _h.WriteCurrentWorld(gen);
            SaveThroughEvents(gen, 100 * gen);
            Written();
        }
        Assert.False(File.Exists(Confirmed(3, 1003)));       // it did prune (beyond the newest 30, no backup needs it)
        Assert.True(File.Exists(Confirmed(2, 1002)), "the generation of the changed backup was pruned: its header was not read again");
        Assert.True(File.Exists(Confirmed(1, 1001)), "the generation of the game's oldest backup was pruned");
    }

    [Fact]
    public void AReloadThatOutwaitsTheWriterNeverTakesAnOlderGeneration()
    {
        // Review 1, finding 2: a load whose wait for the writer ran out read the folder while the confirmation was being
        // written: it listed pending R, the writer then put confirmed R in place and deleted pending R, and the load fell
        // back to R-1. Now (review 2) a load whose wait runs out reads nothing: deferred, then read at a pump.
        using var native = new FakeSavesTable();
        var limit = SaveWriter.DrainLimit;
        var gate = new ManualResetEventSlim();
        try
        {
            FiveBundles(1);
            SaveThroughEvents(1, 100);
            Written();
            Set(0, 10);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            var tick = Environment.CurrentManagedThreadId;
            var reached = new ManualResetEventSlim();
            var raced = 0;
            WorldStore.IoHook = op =>
            {
                if (Environment.CurrentManagedThreadId != tick)
                {
                    if (op == "rename" && !reached.IsSet)
                    {
                        reached.Set();                         // the confirmation, before its rename
                        gate.Wait(Long);
                    }
                    return;
                }
                if (op != "read" || Interlocked.Exchange(ref raced, 1) != 0) return;
                gate.Set();                                    // the load reads: the writer finishes right now
                SpinWait.SpinUntil(() => !File.Exists(Pending(2)), Long);
            };
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            Assert.True(reached.Wait(Long));
            SaveWriter.DrainLimit = TimeSpan.FromMilliseconds(100);   // runs out: the writer stays where it is
            var match = _h.Restart(2, new FakeInstanceWorld());   // the world file of revision 2 is on disk
            SaveWriter.DrainLimit = limit;
            Assert.Equal(DataMatch.None, match);                   // not read: never generation 1 for world file 2
            Assert.False(SavesRuntime.WorldDataReady);
            gate.Set();
            Assert.True(Store.Writer.Drain("test", Long));        // the stalled confirmation finishes
            Pump();
            WorldStore.IoHook = _hook;
            Assert.Equal(DataMatch.Exact, Store.Match);
            Assert.Equal(10, Value(Store, 0));
        }
        finally
        {
            gate.Set();
            WorldStore.IoHook = _hook;
            SaveWriter.DrainLimit = limit;
        }
    }

    [Fact]
    public void ABackupThatWaitsForTheWriterCarriesItsModData()
    {
        // Review 1, finding 3: a backup whose wait for the writer ran out found no confirmation and reported success with no
        // mod data at all. A writer that finishes within the limit: the backup waits for it and carries the generation (one
        // that does not finish fails the backup: ABackupWhileTheWriterHangsFailsInsteadOfHoldingTheTick).
        using var native = new FakeSavesTable();
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var saves = Temp("savegame");
        var file = Path.Combine(saves, "world0.ksd");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        FakeSavesTable.Paths[SavesNative.PathWorldFile] = file;
        FakeSavesTable.Paths[SavesNative.PathBackups] = Temp("backups");
        var limit = SaveWriter.DrainLimit;
        try
        {
            SaveWriter.DrainLimit = Long;
            FiveBundles(1);
            FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
            SaveThroughEvents(1, 100);
            Written();
            Set(0, 10);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            FakeSavesTable.WriteWorldHeader(file, world, 2, 1002);   // the game's world write
            var freeze = FreezeAt("rename");                   // the confirmation stalls until the backup waits for it
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            freeze.Reached();
            freeze.ReleaseWhenAwaited();
            var backup = SavesBackups.Create("slow-disk", 2, 1002, SaveReason.Backup);   // right after the write, as Saves.Backup does
            WorldStore.IoHook = _hook;
            Assert.True(freeze.Released, "the backup did not wait for the writer");
            Assert.Equal(5, backup.DataBundles);
            var info = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(backup.Directory, "backup.json")))!;
            Assert.NotNull(info["dataManifest"]);
        }
        finally
        {
            WorldStore.IoHook = _hook;
            SaveWriter.DrainLimit = limit;
        }
    }

    [Fact]
    public void PruningsLastCleanupStopsForAStagingToo()
    {
        // Review 1, finding 5: the last loop of pruning (old temp files of manifests) did not look for a waiting staging.
        using var native = new FakeSavesTable();
        _h.WriteCurrentWorld(1);
        FiveBundles(1);
        SaveThroughEvents(1, 100);
        Written();
        var manifests = Path.Combine(_h.Root, "manifests");
        for (var i = 0; i < 20; i++)
        {
            var tmp = Path.Combine(manifests, $"0000000001-1001.json.tmp-1-{i}");   // left by a crash an hour ago
            File.WriteAllText(tmp, "{}");
            File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow.AddHours(-1));
        }
        typeof(WorldStore).GetField("_commits", Hidden)!.SetValue(Store, 10);   // the next confirmation prunes
        Dispatch(SavesNative.EvSaving, 200, 2);
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        _h.WriteCurrentWorld(2);
        var freeze = FreezeAt("delete", nth: 2);               // the confirmation deletes its pending manifest, then pruning a temp
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
        freeze.Reached();
        Set(0, 30);
        Dispatch(SavesNative.EvSaving, 300, 3);
        freeze.Release();
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Written();
        // the cleanup stopped at its next file: only the temp file it stood on is gone, the other 19 wait for the next one
        Assert.Equal(19, Directory.GetFiles(manifests, "*.tmp-*").Length);
    }

    [Fact]
    public void AStagingWhoseWriteFailsOnceIsWrittenAgainBeforeTheWorldWrite()
    {
        // Review 1, the failed staging: a write that fails reported "done" at once, so the world write went ahead without
        // its manifest. A failure that passes (a file held for a moment, as an antivirus scan does) is now retried first.
        using var native = new FakeSavesTable();
        FiveBundles(1);
        SaveThroughEvents(1, 100);
        Written();
        var tick = Environment.CurrentManagedThreadId;
        var failed = 0;
        WorldStore.IoHook = op =>
        {
            if (op == "rename" && Environment.CurrentManagedThreadId != tick && Interlocked.Exchange(ref failed, 1) == 0)
                throw new IOException("The process cannot access the file because it is being used by another process.");
        };
        Dispatch(SavesNative.EvSaving, 200, 2);                // its only staging (as for a shutdown save: no snapshot staging)
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Assert.Equal(1, failed);
        Assert.True(File.Exists(Pending(2)), "the world write went ahead without generation 2's pending manifest");
        WorldStore.IoHook = _hook;
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
    }

    // ---- review round 2 ----

    private static void Pump() =>
        typeof(SavesRuntime).GetMethod("Pump", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

    [Fact]
    public void AReloadWhileTheWriterHangsIsDeferredNotHeldAndReadOnceTheWriterIsDone()
    {
        // Review 2, finding 1: a load waited for the writer without a limit, so a disk that never answers held the tick
        // thread for good. Now the load is deferred: no data, nothing saved over it, read at a pump once the writer is done.
        using var native = new FakeSavesTable();
        var limit = SaveWriter.DrainLimit;
        try
        {
            FiveBundles(1);
            SaveThroughEvents(1, 100);
            Written();
            Set(0, 10);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            var freeze = FreezeAt("rename");                   // the confirmation's forced write does not return
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            freeze.Reached();
            SaveWriter.DrainLimit = TimeSpan.FromMilliseconds(200);
            var match = _h.Restart(2, new FakeInstanceWorld(), tick: false);
            SaveWriter.DrainLimit = limit;
            Assert.False(freeze.GaveUp, "the load held the tick thread until the disk answered");
            Assert.Equal(DataMatch.None, match);
            Assert.False(SavesRuntime.WorldDataReady);              // unavailable, as a hosted world's data before its load
            Dispatch(SavesNative.EvSaving, 300, 3);            // a save meanwhile writes nothing over the unread data
            freeze.Release();
            Written();
            Assert.False(File.Exists(Pending(3)));
            Pump();                                            // the writer is done: the next pump reads it
            Assert.True(SavesRuntime.WorldDataReady);
            Assert.Equal(DataMatch.Exact, Store.Match);
            Assert.Equal(10, Value(Store, 0));
        }
        finally
        {
            SaveWriter.DrainLimit = limit;
        }
    }

    [Fact]
    public void ATruncatedManifestFilenameCannotShadowARestoredStaging()
    {
        using var native = new FakeSavesTable();
        BackupSetup();
        FiveBundles(10);
        _h.Save(1);
        // Native retires the canonical exact confirmation when restoring pending.
        // A shortened copy of the old filename must not win the next managed load.
        File.Move(Confirmed(1, 1001), Path.Combine(_h.Root, "manifests", "1-1001.json"));
        Assert.Throws<InvalidDataException>(() => WorldStore.ListManifestFiles(Path.Combine(_h.Root, "manifests")));
        FiveBundles(20);
        _h.StageOnly(1);
        InstanceHarness.Written();
        Assert.Equal(DataMatch.Staged, _h.Restart(1, new FakeInstanceWorld(), tick: false));
        Assert.Equal(20, Value(Store, 0));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("read")]
    public void ATransientLoadFailureCannotBeSavedAsAnEmptyWorld(string operation)
    {
        using var native = new FakeSavesTable();
        BackupSetup();
        FiveBundles(32);
        _h.Save(1);
        WorldStore.IoHook = op => { if (op == operation) throw new IOException("temporarily locked"); };
        _h.Restart(1, new FakeInstanceWorld(), tick: false);
        WorldStore.IoHook = _hook;
        Assert.False(SavesRuntime.WorldDataReady);
        _h.Save(2);
        Assert.False(File.Exists(Pending(2)));
        Assert.False(File.Exists(Confirmed(2, 1002)));
        Assert.True(Store.RetryLoad());
        Assert.True(SavesRuntime.WorldDataReady);
        Assert.Equal(32, Value(Store, 0));
    }

    private (Guid World, string File) BackupSetup()
    {
        var world = Guid.NewGuid();
        InstanceHarness.OpenFolder(_h.Root, world.ToString());
        var saves = Temp("savegame");
        var file = Path.Combine(saves, "world0.ksd");
        FakeSavesTable.Paths[SavesNative.PathSaveDir] = saves;
        FakeSavesTable.Paths[SavesNative.PathWorldFile] = file;
        FakeSavesTable.Paths[SavesNative.PathBackups] = Temp("backups");
        return (world, file);
    }

    [Fact]
    public void ABackupWhileTheWriterHangsFailsInsteadOfHoldingTheTick()
    {
        // Review 2, finding 1, for backups: the backup fails after the writer's limit instead of waiting for good.
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        var limit = SaveWriter.DrainLimit;
        try
        {
            FiveBundles(1);
            FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
            SaveThroughEvents(1, 100);
            Written();
            Set(0, 10);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            FakeSavesTable.WriteWorldHeader(file, world, 2, 1002);
            var freeze = FreezeAt("rename");
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            freeze.Reached();
            SaveWriter.DrainLimit = TimeSpan.FromMilliseconds(200);
            Assert.Throws<InvalidOperationException>(() => SavesBackups.Create("hung-disk", 2, 1002, SaveReason.Backup));
            Assert.False(freeze.GaveUp, "the backup held the tick thread until the disk answered");
            Assert.Empty(Directory.EnumerateFileSystemEntries(FakeSavesTable.Paths[SavesNative.PathBackups]));
        }
        finally
        {
            SaveWriter.DrainLimit = limit;
        }
    }

    [Fact]
    public void ABackupOfAGenerationThatCouldNotBeWrittenFails()
    {
        // Review 2, finding 2: the manifests could not be written at all (tries, then the confirmation's try); the writer is
        // idle, and the backup used to publish a world file with no mod data as a success.
        using var native = new FakeSavesTable();
        var (world, file) = BackupSetup();
        var retry = SidecarFiles.RetryMs;
        try
        {
            SidecarFiles.RetryMs = 1;
            FiveBundles(1);
            FakeSavesTable.WriteWorldHeader(file, world, 1, 1001);
            SaveThroughEvents(1, 100);
            Written();
            var tick = Environment.CurrentManagedThreadId;
            WorldStore.IoHook = op =>
            {
                if (op == "create" && Environment.CurrentManagedThreadId != tick) throw new IOException("Access to the path is denied.");
            };
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            FakeSavesTable.WriteWorldHeader(file, world, 2, 1002);
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            Written();
            WorldStore.IoHook = _hook;
            Assert.False(File.Exists(Pending(2)));
            Assert.Throws<InvalidOperationException>(() => SavesBackups.Create("no-data", 2, 1002, SaveReason.Backup));
            Assert.Empty(Directory.EnumerateFileSystemEntries(FakeSavesTable.Paths[SavesNative.PathBackups]));
        }
        finally
        {
            WorldStore.IoHook = _hook;
            SidecarFiles.RetryMs = retry;
        }
    }

    [Fact]
    public void AConfirmationOfAGenerationNotStagedInThisSessionStagesItLate()
    {
        // The save began before Kiln.Saves was started: its confirmation stages it first, as before.
        using var native = new FakeSavesTable();
        FiveBundles(2);
        Dispatch(SavesNative.EvWritten, 100, 7, saveSeq: 99, unix: 1007);
        Written();
        Assert.True(File.Exists(Confirmed(7, 1007)));
        Assert.Equal(DataMatch.Exact, _h.Restart(7, new FakeInstanceWorld()));
        Assert.Equal(6, Value(Store, 4));
    }

    private sealed class Capture : IKilnBackend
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

/// <summary>Every guarantee above again with Kiln's task pool off for the session (0.2.0-dev.32.37: a core and a Kiln.Host of
/// two builds, the owner's hosted world): the writer runs on a thread of its own then, and keeps all of them.</summary>
[Collection("instance data")]
public sealed class WriterOrderOwnThreadTests : WriterOrderTests
{
    public WriterOrderOwnThreadTests()
    {
        Assert.True(Store.Writer.Stop("own-thread tests start"), "the writer did not stop");
        TestPool.Pool.Unavailable = "the core is build 0.2.0-test+1.aaaaaaa, Kiln.Host is build 0.2.0-test+1.bbbbbbb: the task table is only used within one build";
    }

    public override void Dispose()
    {
        try
        {
            base.Dispose();
            Assert.True(Store.Writer.Stop("own-thread tests end"), "the writer's own thread did not stop");
        }
        finally
        {
            TestPool.Pool.Unavailable = null;
        }
    }
}
