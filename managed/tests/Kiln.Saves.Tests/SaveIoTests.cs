// SPDX-License-Identifier: MIT
// saves-io (the patch after 0.2.0-dev.32.11): on a player's slow disk (renames of 3 to 6 s, forced writes of seconds) each
// autosave wrote its files two or three times: the save request's staging, then the snapshot staging (and kiln.items.storage's
// captures-done staging) that replaced it, each with a forced write per file, plus the confirmation. A save now writes its
// staging once (the earlier stagings of the save wait for the last, bounded), forces one file (its pending manifest; the
// blobs and the confirmation are written through), and stays what it was for a crash: the old generation or the new one,
// never a torn one; the world write still waits for the staging's files.
using System.Diagnostics;
using System.Reflection;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class SaveIoTests : IDisposable
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private readonly InstanceHarness _h = new();
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly TimeSpan _hold = SaveWriter.HoldLimit;
    private readonly int _attempts = SidecarFiles.WriteAttempts;
    private readonly Func<long> _clock = DiskTime.Clock;
    private readonly List<string> _copies = [];
    private readonly List<ManualResetEventSlim> _gates = [];

    public void Dispose()
    {
        WorldStore.IoHook = _hook;
        foreach (var g in _gates) g.Set();
        SaveWriter.HoldLimit = _hold;
        SidecarFiles.WriteAttempts = _attempts;
        DiskTime.Clock = _clock;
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

    /// <summary>Assert.Equal whose failure line starts with "error" (the runner's log keeps those lines).</summary>
    private static void Is<T>(T expected, T actual, string what) =>
        Assert.True(EqualityComparer<T>.Default.Equals(expected, actual), $"error {what}: expected {expected}, got {actual}");

    private string Pending(uint revision) => Path.Combine(_h.Root, "manifests", $"{revision:D10}.pending.json");

    private static void FiveBundles(int value)
    {
        for (var i = 0; i < 5; i++)
            Store.GetBundleRaw($"world/mod-{i}", $"mod-{i}").Keys["state"] = new WorldStore.Slot { Json = $"{{\"v\":{value + i}}}" };
    }

    private static void Set(int mod, int value) => Store.GetBundleRaw($"world/mod-{mod}", $"mod-{mod}").Keys["state"].Json = $"{{\"v\":{value}}}";

    private static int Value(WorldStore store, int mod) =>
        int.Parse(store.FindBundle($"world/mod-{mod}")!.Keys["state"].Json!.Split(':')[1].TrimEnd('}'));

    private static void Dispatch(uint kind, ulong seq, uint revision, ulong saveSeq = 0, uint unix = 0) =>
        typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new SavesNative.Event { Kind = kind, Seq = seq, Revision = revision, SaveSeq = saveSeq, WorldUnix = unix, Reason = (uint)SaveReason.Autosave }]);

    /// <summary>A save as the game makes it: the request, the snapshot staging at the next Post, the world write (which
    /// waits for the writer as kiln.saves makes it wait), the confirmation.</summary>
    private static TimeSpan Save(uint gen, ulong seq, Action? beforeSnapshot = null)
    {
        Dispatch(SavesNative.EvSaving, seq, gen);
        beforeSnapshot?.Invoke();
        Dispatch(SavesNative.EvSnapshot, seq + 1, gen, saveSeq: seq);
        var waited = FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Dispatch(SavesNative.EvWritten, seq + 2, gen, saveSeq: seq, unix: 1000 + gen);
        return waited;
    }

    private sealed class Capture : IKilnBackend
    {
        private readonly List<(ulong Ticket, string Text)> _lines = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;

        public void Log(ulong owner, LogLevel level, string text)
        {
            lock (_lines) _lines.Add((FakeSavesTable.CompletedOnThread, text));
        }

        public string Single(ulong ticket, string start)
        {
            bool Matches((ulong Ticket, string Text) line) => line.Ticket == ticket && line.Text.StartsWith(start, StringComparison.Ordinal);
            // Drain waits for files. The log line can still be on its way.
            Assert.True(SpinWait.SpinUntil(() => { lock (_lines) return _lines.Any(Matches); }, Long));
            lock (_lines) return Assert.Single(_lines, Matches).Text;
        }
    }

    /// <summary>Counts the file operations of the save path by name (the writer's thread and the tick thread alike).</summary>
    private sealed class Ops
    {
        private readonly Dictionary<string, int> _n = [];
        public Action<string>? Then;

        public Action<string> Hook => op =>
        {
            lock (_n) _n[op] = _n.GetValueOrDefault(op) + 1;
            Then?.Invoke(op);
        };

        public int this[string op]
        {
            get
            {
                lock (_n) return _n.GetValueOrDefault(op);
            }
        }

        public void Clear()
        {
            lock (_n) _n.Clear();
        }
    }

    private string CopyAsACrashLeavesIt()
    {
        var copy = Path.Combine(AppContext.BaseDirectory, "instance-tests", "crash-" + Guid.NewGuid().ToString("N"));
        foreach (var f in Directory.EnumerateFiles(_h.Root, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(copy, Path.GetRelativePath(_h.Root, f));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            try
            {
                File.Copy(f, to);
            }
            catch (IOException) when (f.Contains(".tmp-", StringComparison.Ordinal))
            {
                // a temp file the writer still holds open (Windows): no load ever reads one; a crash leaves it as junk
                File.WriteAllBytes(to, new byte[17]);
            }
        }
        Directory.CreateDirectory(Path.Combine(copy, "manifests"));
        Directory.CreateDirectory(Path.Combine(copy, "blobs"));
        _copies.Add(copy);
        return copy;
    }

    private static WorldStore StartOn(string folder, uint revision)
    {
        var store = new WorldStore();
        typeof(WorldStore).GetProperty("Root")!.SetValue(store, folder);
        typeof(WorldStore).GetProperty("WorldId")!.SetValue(store, "instances-unit");
        typeof(WorldStore).GetField("_opened", Hidden)!.SetValue(store, true);
        typeof(WorldStore).GetMethod("Load", Hidden)!.Invoke(store, [revision, 1000 + revision]);
        return store;
    }

    [Fact]
    public void The_forced_manifest_flush_covers_its_installed_name()
    {
        var path = Pending(77);
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"revision\":77}");
        var sawFlush = false;
        WorldStore.IoHook = op =>
        {
            if (op != "flush") return;
            sawFlush = true;
            Assert.True(File.Exists(path), "error the forced flush ran before the manifest rename");
        };
        var disk = new DiskTime();
        WorldStore.WriteAtomic(path, bytes, ref disk);
        Assert.True(sawFlush);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void Written_through_files_replace_atomically_even_with_long_Windows_paths()
    {
        var folder = Path.Combine(_h.Root, new string('a', 110), new string('b', 110));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "sidecar.json");
        Assert.True(path.Length > 260);
        var disk = new DiskTime();
        WorldStore.WriteAtomic(path, [1, 2, 3], ref disk, WorldStore.Durability.Through);
        WorldStore.WriteAtomic(path, [4, 5, 6], ref disk, WorldStore.Durability.Through);
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
        Assert.Equal(2, disk.Files);
        Assert.Equal(2, disk.Through);
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp-*"));
        // Native rename failures must still be IOExceptions, so the writer's bounded retry path handles them.
        Assert.Throws<IOException>(() => WorldStore.WriteAtomic(folder, [7], ref disk, WorldStore.Durability.Through));
    }

    [Fact]
    public void ASaveWritesItsStagingOnceAndForcesOneFile()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        Save(1, 100);
        Written();
        var ops = new Ops();
        WorldStore.IoHook = ops.Hook;
        for (uint gen = 2, seq = 200; gen <= 4; gen++, seq += 10)
        {
            ops.Clear();
            var (writes, forced) = (Interlocked.Read(ref WorldStore.FilesWritten), Interlocked.Read(ref WorldStore.FilesForced));
            Set(0, 10 * (int)gen);                                     // the save request's staging sees this change
            Save(gen, seq, beforeSnapshot: () => Set(1, 20 * (int)gen));   // and the last simulation step one more
            Written();
            Is(1, ops["flush"], "ops['flush']");                             // the pending manifest: the save's one forced write
            Is(1L, Interlocked.Read(ref WorldStore.FilesForced) - forced, "Interlocked.Read(ref WorldStore.FilesForced) - forced");
            // two new blobs and the pending manifest, once each, then the confirmation: nothing written twice
            Is(4L, Interlocked.Read(ref WorldStore.FilesWritten) - writes, "Interlocked.Read(ref WorldStore.FilesWritten) - writes");
            Is(4, ops["rename"], "ops['rename']");
            Assert.False(File.Exists(Pending(gen)));
        }
        Is(DataMatch.Exact, _h.Restart(4, new FakeInstanceWorld()), "_h.Restart(4, new FakeInstanceWorld())");
        Is(40, Value(Store, 0), "Value(Store, 0)");
        Is(80, Value(Store, 1), "Value(Store, 1)");
        Assert.Empty(Directory.EnumerateFiles(_h.Root, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void TheCapturesDoneStagingIsTheSavesOnlyWriteWhenStorageStagesThere()
    {
        using var native = new FakeSavesTable();
        var storage = Store.Storage.Native;
        Store.Storage.Native = new CapturesDoneStorage();
        SaveWriter.HoldLimit = TimeSpan.FromMinutes(5);                // only the captures-done staging lets the held one go
        try
        {
            FiveBundles(1);
            Dispatch(SavesNative.EvSaving, 100, 1);
            Dispatch(SavesNative.EvSnapshot, 101, 1, saveSeq: 100);
            Store.Stage(1, SaveReason.Unknown, late: false, snapshot: true, capturesDone: true);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Dispatch(SavesNative.EvWritten, 102, 1, saveSeq: 100, unix: 1001);
            Written();
            var ops = new Ops();
            WorldStore.IoHook = ops.Hook;
            Set(2, 33);
            Dispatch(SavesNative.EvSaving, 200, 2);
            Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
            Thread.Sleep(150);                                         // the snapshot staging is not written: it waits too
            Is(0, ops["create"], "ops['create']");
            Set(3, 44);                                                // the captures change what is saved
            Store.Stage(2, SaveReason.Unknown, late: false, snapshot: true, capturesDone: true);
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            Written();
            Is(1, ops["flush"], "ops['flush']");
            Is(4, ops["rename"], "ops['rename']");                            // two blobs, the pending manifest, the confirmation
            Is(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()), "_h.Restart(2, new FakeInstanceWorld())");
            Is(33, Value(Store, 2), "Value(Store, 2)");
            Is(44, Value(Store, 3), "Value(Store, 3)");
        }
        finally
        {
            Store.Storage.Native = storage;
        }
    }

    [Fact]
    public void AStagingNothingReplacesIsWrittenAfterItsHoldAndTheNextSaveDoesNotWaitForWhatDidNotCome()
    {
        // Finish releases Drain before it reports progress and logs. Let another world's final
        // generation 2 complete its file work before we install the capture, then finish logging.
        using var ready = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var earlier = new SaveWriter();
        var job = new SaveWriter.StageJob
        {
            Epoch = 0, Root = Path.Combine(_h.Root, "earlier"), WorldId = "earlier", Gen = 2, Reason = SaveReason.Autosave,
            Late = false, Snapshot = false, Bundles = [], CreatedUnixMs = 0, Kiln = "test",
            Finished = _ => { ready.Set(); resume.Wait(Long); },
        };
        var thread = new Thread(() => earlier.Stage(job)) { IsBackground = true };
        thread.Start();
        Assert.True(ready.Wait(Long));
        Assert.True(earlier.Drain("earlier", Long));
        using var native = new FakeSavesTable();
        var backend = Backend.Current;
        var log = new Capture();
        try
        {
            Backend.Current = log;
            resume.Set();
            Assert.True(thread.Join(Long));
            SaveWriter.HoldLimit = TimeSpan.FromMilliseconds(400);
            FiveBundles(1);
            Save(1, 100);
            Written();
            Set(0, 7);
            Dispatch(SavesNative.EvSaving, 200, 2);                    // no snapshot staging this time (the game paused)
            FakeSavesTable.WaitLikeTheWorldWrite(Long);                // held, then written: the world write never strands
            Assert.True(File.Exists(Pending(2)), "error the pending manifest of 2 is not there");
            Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
            Written();
            Assert.Contains("written after waiting 400 ms for a later staging of this save that did not come",
                            log.Single(FakeSavesTable.Issued, "Kiln.Saves: staged mod data generation 2 "));
            SaveWriter.HoldLimit = TimeSpan.FromMinutes(5);            // a staging held now would not be written in time
            Set(0, 8);
            Dispatch(SavesNative.EvSaving, 300, 3);                    // learnt: no snapshot staging came, none is waited for
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Dispatch(SavesNative.EvWritten, 302, 3, saveSeq: 300, unix: 1003);
            Is(DataMatch.Exact, _h.Restart(3, new FakeInstanceWorld()), "_h.Restart(3, new FakeInstanceWorld())");
            Is(8, Value(Store, 0), "Value(Store, 0)");
        }
        finally
        {
            Backend.Current = backend;
        }
    }

    [Fact]
    public void AReadOfTheFolderDoesNotWaitForAHeldStaging()
    {
        using var native = new FakeSavesTable();
        SaveWriter.HoldLimit = TimeSpan.FromMinutes(5);                // longer than the drain below waits
        FiveBundles(1);
        Save(1, 100);
        Written();
        Set(0, 9);
        Dispatch(SavesNative.EvSaving, 200, 2);
        Written();                                                     // a drain (a world close, the shutdown) writes it now
        Assert.True(File.Exists(Pending(2)), "error the pending manifest of 2 is not there");
    }

    [Fact]
    public void ASlowRenameHoldsTheWorldWriteNotTheTickThreadAndTheSaveIsWrittenOnce()
    {
        using var native = new FakeSavesTable();
        SaveWriter.HoldLimit = Long;                                   // only the snapshot staging replaces the request's
        FiveBundles(1);
        Save(1, 100);
        Written();
        var tick = Environment.CurrentManagedThreadId;
        var gate = new ManualResetEventSlim();
        _gates.Add(gate);
        var gaveUp = false;
        var ops = new Ops
        {
            Then = op =>
            {
                if (op == "rename" && Environment.CurrentManagedThreadId != tick && !gate.Wait(Long)) gaveUp = true;
            },
        };
        WorldStore.IoHook = ops.Hook;
        Set(0, 11);
        Dispatch(SavesNative.EvSaving, 200, 2);                        // both return while the disk does not finish a rename
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
        Assert.False(gaveUp, "error the tick thread waited for the disk");
        Assert.Throws<TimeoutException>(() => FakeSavesTable.WaitLikeTheWorldWrite(TimeSpan.Zero));
        gate.Set();
        FakeSavesTable.WaitLikeTheWorldWrite(Long);
        Is(2, ops["rename"], "ops['rename']");                                // one blob and one pending manifest: not twice
        Is(1, ops["flush"], "ops['flush']");
        Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002);
        Written();
        Is(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()), "_h.Restart(2, new FakeInstanceWorld())");
        Is(11, Value(Store, 0), "Value(Store, 0)");
    }

    [Fact]
    public void AFailedRenameIsTriedAgainAndOneThatNeverWorksLeavesTheOldGeneration()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        Save(1, 100);
        Written();
        var failures = 1;
        var tick = Environment.CurrentManagedThreadId;
        WorldStore.IoHook = op =>
        {
            if (op == "rename" && Environment.CurrentManagedThreadId != tick && Interlocked.Decrement(ref failures) >= 0)
                throw new IOException("the file is in use (an antivirus scan)");
        };
        Set(0, 12);
        Save(2, 200);                                                  // one failed rename: tried again, written
        Written();
        Is(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()), "_h.Restart(2, new FakeInstanceWorld())");
        Is(12, Value(Store, 0), "Value(Store, 0)");

        failures = int.MaxValue;
        SidecarFiles.WriteAttempts = 2;
        Set(0, 13);
        Dispatch(SavesNative.EvSaving, 300, 3);
        Dispatch(SavesNative.EvSnapshot, 301, 3, saveSeq: 300);
        FakeSavesTable.WaitLikeTheWorldWrite(Long);                    // every try failed: the world write goes without it
        Written();
        var crash = CopyAsACrashLeavesIt();                            // a crash now, with world file 3 on disk
        var after = StartOn(crash, 3);
        Is(DataMatch.Older, after.Match, "after.Match");                    // generation 2, whole: never a torn generation 3
        Is(2u, after.Generation, "after.Generation");
        Is(12, Value(after, 0), "Value(after, 0)");
        Assert.Empty(Directory.EnumerateFiles(crash, "*.json", SearchOption.AllDirectories)
                              .Where(f => f.Contains("0000000003", StringComparison.Ordinal)));
        WorldStore.IoHook = _hook;
    }

    [Fact]
    public void ACrashAtAnyFileOfTheOneWriteLeavesTheOldOrTheNewGeneration()
    {
        using var native = new FakeSavesTable();
        FiveBundles(1);
        Save(1, 100);
        Written();
        var tick = Environment.CurrentManagedThreadId;
        foreach (var (op, nth) in new[] { ("create", 1), ("flush", 1), ("rename", 1), ("create", 2), ("rename", 2) })
            try
            {
                CrashAt(op, nth, tick);
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                throw new Xunit.Sdk.XunitException($"error at {op} #{nth}: {e.GetType().Name}: {e.Message} | {e.InnerException?.Message}");
            }
    }

    private void CrashAt(string op, int nth, int tick)
    {
        {
            var gen = Store.Generation + 1;
            Set(0, 100 + (int)gen);
            var reached = new ManualResetEventSlim();
            var gate = new ManualResetEventSlim();
            _gates.Add(gate);
            var seen = 0;
            WorldStore.IoHook = o =>
            {
                if (o != op || Environment.CurrentManagedThreadId == tick || Interlocked.Increment(ref seen) != nth) return;
                reached.Set();
                gate.Wait(Long);
            };
            Dispatch(SavesNative.EvSaving, 1000 * gen, gen);
            Dispatch(SavesNative.EvSnapshot, 1000 * gen + 1, gen, saveSeq: 1000 * gen);
            Assert.True(reached.Wait(Long), $"error: the writer never reached {op} #{nth}");
            var crash = CopyAsACrashLeavesIt();                        // the world write still waits: world file gen - 1
            gate.Set();
            WorldStore.IoHook = _hook;
            var after = StartOn(crash, gen - 1);
            Is(DataMatch.Exact, after.Match, $"a crash at {op} #{nth}: after.Match");
            Is(gen == 2 ? 1 : 100 + (int)gen - 1, Value(after, 0), $"a crash at {op} #{nth}: Value(after, 0)");
            FakeSavesTable.WaitLikeTheWorldWrite(Long);
            Dispatch(SavesNative.EvWritten, 1000 * gen + 2, gen, saveSeq: 1000 * gen, unix: 1000 + gen);
            Written();
        }
    }

    [Fact]
    public void TheLineSaysHowTheFilesReachedTheDisk()
    {
        var disk = new DiskTime { Files = 3, Through = 2 };
        Assert.StartsWith("3 files written (1 forced to disk, 2 written through): ", disk.Text(1));
        disk = new DiskTime { Files = 2, Unforced = 2 };
        Assert.StartsWith("2 files written (2 not forced to disk): ", disk.Text(1));
        disk = new DiskTime { Files = 1 };
        Assert.StartsWith("1 file written: ", disk.Text(1));
    }

    // dev.33 integration review (the 0.2.0-dev.32.12 merge): owned entity receipts through saves-io's writer, where a save's
    // earlier stagings wait and are replaced by its last one and the confirmation is written through. A receipt names only
    // the revision the confirmed generation holds, only after its confirmation is on disk, and a failed confirmation
    // acknowledges nothing until a later save confirms it.
    [Fact]
    public async Task Owned_record_receipts_follow_the_saves_last_staging_and_its_written_through_confirmation()
    {
        using var native = new FakeSavesTable();
        var storage = Store.Storage.Native;
        Store.Storage.Native = new CapturesDoneStorage();
        var world = Guid.NewGuid();
        OpenFolder(_h.Root, world.ToString());
        try
        {
            void SaveWith(uint gen, ulong seq, Action? afterRequest = null, Action? beforeWrite = null)
            {
                OwnedDispatch(SavesNative.EvSaving, seq, gen, world);
                afterRequest?.Invoke();
                OwnedDispatch(SavesNative.EvSnapshot, seq + 1, gen, world, saveSeq: seq);
                Store.Stage(gen, SaveReason.Unknown, late: false, snapshot: true, capturesDone: true);
                FakeSavesTable.WaitLikeTheWorldWrite(Long);
                beforeWrite?.Invoke();
                OwnedDispatch(SavesNative.EvWritten, seq + 2, gen, world, saveSeq: seq, unix: 1000 + gen);
                Written();
            }

            FiveBundles(1);
            SaveWith(1, 100);  // the session learns its three stagings: the request's and the snapshot's now wait for the last
            var horse = TestMods.As(_h.Mod, () => OwnedEntityRecords.Create(Hero, "sword-mod:horse", "Ash", 1, "{}", desiredPresence: true));
            OwnedEntityChange? renamed = null;
            var ops = new Ops();
            SaveWith(2, 200,
                afterRequest: () => renamed = TestMods.As(_h.Mod, () =>
                    OwnedEntityRecords.Update(horse.Record, "Bramble", 1, "{}", desiredPresence: true)),
                beforeWrite: () =>
                {
                    Assert.False(renamed!.Receipt.IsCompleted);  // staged and on disk, but no world write yet
                    ops.Then = op =>
                    {
                        if (op == "rename") throw new IOException("test: the confirmation's rename fails");
                    };
                    WorldStore.IoHook = ops.Hook;
                });
            WorldStore.IoHook = _hook;
            Assert.True(horse.Receipt.IsCompleted);
            Assert.Null(await horse.Receipt);           // replaced before any staging of it was confirmed
            Assert.False(renamed!.Receipt.IsCompleted);  // its confirmation failed: nothing acknowledged
            Assert.Equal(1, ops["rename"]);

            SaveWith(3, 300);
            Assert.True(renamed.Receipt.IsCompleted);
            var receipt = (await renamed.Receipt)!;
            Assert.Equal((world.ToString(), 2ul, 3u, 1003u, false),
                (receipt.WorldId, receipt.RecordRevision, receipt.WorldRevision, receipt.WorldUnix, receipt.Deleted));
            Assert.True(File.Exists(WorldStore.CommittedPath(_h.Root, 3, 1003)));
        }
        finally
        {
            Store.Storage.Native = storage;
        }
    }

    private static unsafe void OwnedDispatch(uint kind, ulong seq, uint revision, Guid world, ulong saveSeq = 0, uint unix = 0)
    {
        var ev = new SavesNative.Event
        {
            Kind = kind, Seq = seq, Revision = revision, SaveSeq = saveSeq, WorldUnix = unix,
            Reason = (uint)SaveReason.Autosave, Flags = SavesNative.FlagHasGuid,
        };
        Assert.True(world.TryWriteBytes(new Span<byte>(ev.Guid, 16)));
        typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [ev]);
    }

    private sealed class CapturesDoneStorage : IPlayerStoragePersistence
    {
        public bool StagesAtCapturesDone => true;
        public IReadOnlyDictionary<string, int> Registrations { get; } = new Dictionary<string, int>();
        public StorageFreeze? Freeze(CharacterKey character, EntityId player, uint generation) => null;
        public string? WitnessOf(EntityId player) => null;
        public void Restore(EntityId player, System.Text.Json.Nodes.JsonObject storages, bool paired, string source, long revision) { }
        public void Park(EntityId player, System.Text.Json.Nodes.JsonObject parked) { }
    }

    private static unsafe string WorstOf(SavesIoNative.Sample s) => new((sbyte*)s.Worst);

    [Fact]
    public void EveryJobOfTheWriterReportsHowItReachedTheDiskForTickStats()
    {
        // tick-stats.jsonl's "saves" section (kiln.saves io_stats.h) counts what the writer reports through kiln.saves'
        // kiln.internal.saves.io: a slow disk shows there, per minute, without reading kiln.log
        using var native = new FakeSavesTable(io: true);
        FiveBundles(1);
        Save(1, 100);
        Written();
        FakeSavesTable.IoSamples.Clear();
        var tick = Environment.CurrentManagedThreadId;
        var time = 0L;                         // the file operations' clock: only the slow renames turn it
        DiskTime.Clock = () => Interlocked.Read(ref time);
        WorldStore.IoHook = op =>
        {
            if (op != "rename" || Environment.CurrentManagedThreadId == tick) return;
            Thread.Sleep(350);                                         // a slow disk's renames: the work takes this long too
            Interlocked.Add(ref time, Stopwatch.Frequency * 3 / 10);
        };
        Set(0, 21);
        Save(2, 200);
        Written();
        WorldStore.IoHook = _hook;
        var samples = FakeSavesTable.IoSamples.ToArray();
        var staging = samples.Where(s => s.Kind == SavesIoNative.Staging).ToArray();
        var confirmation = samples.Where(s => s.Kind == SavesIoNative.Confirmation).ToArray();
        Is(1, staging.Length, "stagings reported (one write per save)");
        Is(1, confirmation.Length, "confirmations reported");
        Is(2u, staging[0].Files, "the staging's files (its new blob and its pending manifest)");
        Is(1u, staging[0].Forced, "the staging's forced files");
        Is(1u, staging[0].Through, "the staging's files written through");
        Is(0u, staging[0].Flags, "the staging's flags (written off the tick thread, not failed)");
        Assert.True(staging[0].WorstMs >= 250 && staging[0].WorkMs >= staging[0].WorstMs,
                    $"error the staging's slowest operation {staging[0].WorstMs:F0} ms of {staging[0].WorkMs:F0} ms");
        Assert.True(WorstOf(staging[0]).StartsWith("renaming ", StringComparison.Ordinal), "error worst: " + WorstOf(staging[0]));
        Is(1u, confirmation[0].Files, "the confirmation's files");
        Is(0u, confirmation[0].Forced, "the confirmation's forced files");
        Is(1u, confirmation[0].Through, "the confirmation's files written through");
    }
}
