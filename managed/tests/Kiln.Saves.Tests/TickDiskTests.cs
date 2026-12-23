// SPDX-License-Identifier: MIT
// Issue #39, after dev.29: on a hard drive the save path's file work still held the server's tick for seconds. The player's
// dev.29 log: a confirmation in Pre of 3955.7 ms (pruning 3167.6 ms), one of 4620.6 ms with nothing forced to disk and
// nearly all of it not itemised, a save request's staging of 3425.4 ms. These tests stop the disk under the writer's file
// operations (WorldStore.IoHook) and check that the tick thread's calls (the game's save request, the snapshot staging in
// Post, the confirmation in Pre) touch no file and return while it does not answer, and that the files are still there, in
// the same order, for the game's world write and for the next start.
using System.Reflection;
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class TickDiskTests : IDisposable
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);   // the stopped disk answers after all: only a hang
    private static readonly TimeSpan Writer = TimeSpan.FromSeconds(60);

    private readonly InstanceHarness _h = new();
    private readonly List<(string Op, int Thread)> _ops = [];
    private readonly Action<string>? _hook = WorldStore.IoHook;
    private readonly ManualResetEventSlim _disk = new(true);   // set: the disk answers
    private volatile bool _gaveUp;                             // it was waited for until Hang ran out

    public void Dispose()
    {
        _disk.Set();
        WorldStore.IoHook = _hook;
        _h.Dispose();
    }

    private string Pending(uint revision) => Path.Combine(_h.Root, "manifests", $"{revision:D10}.pending.json");
    private string Confirmed(uint revision, uint unix) => Path.Combine(_h.Root, "manifests", $"{revision:D10}-{unix}.json");

    private static void FiveBundles(int value)
    {
        for (var i = 0; i < 5; i++)
            Store.GetBundleRaw($"world/mod-{i}", $"mod-{i}").Keys["state"] = new WorldStore.Slot { Json = $"{{\"v\":{value + i}}}" };
    }

    private static int Value(int mod) =>
        int.Parse(Store.FindBundle($"world/mod-{mod}")!.Keys["state"].Json!.Split(':')[1].TrimEnd('}'));

    private static void Dispatch(uint kind, ulong seq, uint revision, ulong saveSeq = 0, uint unix = 0) =>
        typeof(SavesRuntime).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [new SavesNative.Event { Kind = kind, Seq = seq, Revision = revision, SaveSeq = saveSeq, WorldUnix = unix, Reason = (uint)SaveReason.Autosave }]);

    /// <summary>The disk stops: a file operation off this thread (only those whose name passes <paramref name="which"/>) does
    /// not return until <see cref="DiskAnswers"/>. Every operation is recorded with the thread that did it.</summary>
    private void StoppedDisk(Func<string, bool>? which = null)
    {
        _disk.Reset();
        var tick = Environment.CurrentManagedThreadId;
        WorldStore.IoHook = op =>
        {
            lock (_ops) _ops.Add((op, Environment.CurrentManagedThreadId));
            if ((which == null || which(op)) && Environment.CurrentManagedThreadId != tick && !_disk.Wait(Hang)) _gaveUp = true;
        };
    }

    private void DiskAnswers() => _disk.Set();

    private void DiskAsBefore() => WorldStore.IoHook = _hook;

    /// <summary>One tick-thread call: it does no file operation on this thread and does not wait for the stopped disk.</summary>
    private void OnTheTick(string what, Action call)
    {
        int before;
        lock (_ops) before = _ops.Count;
        call();
        string[] here;
        lock (_ops) here = _ops.Skip(before).Where(o => o.Thread == Environment.CurrentManagedThreadId).Select(o => o.Op).ToArray();
        Assert.True(here.Length == 0, $"{what}: {here.Length} file operation(s) on the tick thread ({string.Join(", ", here)})");
        Assert.False(_gaveUp, $"{what} waited for the disk");
    }

    /// <summary>The first save of the session, at full speed: generation 1 confirmed, the code paths warm.</summary>
    private void FirstSave()
    {
        FiveBundles(1);
        Dispatch(SavesNative.EvSaving, 100, 1);
        Dispatch(SavesNative.EvSnapshot, 101, 1, saveSeq: 100);
        FakeSavesTable.WaitLikeTheWorldWrite(Writer);
        Dispatch(SavesNative.EvWritten, 102, 1, saveSeq: 100, unix: 1001);
        Written();
    }

    [Fact]
    public void AnAutosaveWithChangedDataTouchesNoFileOnTheTickThread()
    {
        using var native = new FakeSavesTable();
        FirstSave();
        Store.GetBundleRaw("world/mod-2", "mod-2").Keys["state"].Json = "{\"v\":20}";   // a new blob and a forced manifest
        StoppedDisk();
        OnTheTick("the save request's staging", () => Dispatch(SavesNative.EvSaving, 200, 2));
        Store.GetBundleRaw("world/mod-3", "mod-3").Keys["state"].Json = "{\"v\":30}";   // the last simulation step changed it
        OnTheTick("the snapshot staging (Post)", () => Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200));
        // The game's Save2Thread writes the world file only once the generation's pending manifest is on disk.
        Assert.Throws<TimeoutException>(() => FakeSavesTable.WaitLikeTheWorldWrite(TimeSpan.Zero));
        DiskAnswers();
        FakeSavesTable.WaitLikeTheWorldWrite(Writer);
        Assert.True(File.Exists(Pending(2)));
        StoppedDisk();
        OnTheTick("the confirmation (Pre)", () => Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002));
        DiskAnswers();
        Written();                                                                       // the writer's files
        DiskAsBefore();
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));   // a new process finds generation 2 confirmed
        Assert.Equal(20, Value(2));
        Assert.Equal(30, Value(3));
        Assert.True(File.Exists(Confirmed(2, 1002)));
        Assert.False(File.Exists(Pending(2)));
    }

    [Fact]
    public void AnUnchangedAutosaveTouchesNoFileOnTheTickThread()
    {
        // The player's 4620.6 ms: "bundles as in generation 1776: not forced to disk", 0.0 ms forcing, 0.4 ms renaming.
        using var native = new FakeSavesTable();
        FirstSave();
        StoppedDisk();
        OnTheTick("the save request's staging", () => Dispatch(SavesNative.EvSaving, 200, 2));
        OnTheTick("the snapshot staging (Post)", () => Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200));
        DiskAnswers();
        FakeSavesTable.WaitLikeTheWorldWrite(Writer);
        Assert.True(File.Exists(Pending(2)));
        StoppedDisk();
        OnTheTick("the confirmation (Pre)", () => Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002));
        DiskAnswers();
        Written();                                                                       // the writer's files
        DiskAsBefore();
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
        Assert.Equal(1, Value(0));
        Assert.Equal(5, Value(4));
    }

    [Fact]
    public void PruningAfterAConfirmationRunsOffTheTickThread()
    {
        // The player's 3955.7 ms confirmation, 3167.6 ms of it pruning (every manifest and world header read).
        using var native = new FakeSavesTable();
        _h.WriteCurrentWorld(1);
        FirstSave();
        typeof(WorldStore).GetField("_commits", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Store, 10);  // the 11th prunes
        Dispatch(SavesNative.EvSaving, 200, 2);
        Dispatch(SavesNative.EvSnapshot, 201, 2, saveSeq: 200);
        FakeSavesTable.WaitLikeTheWorldWrite(Writer);
        _h.WriteCurrentWorld(2);
        StoppedDisk(op => op is "list" or "read" or "delete");
        OnTheTick("the confirmation that prunes (Pre)", () => Dispatch(SavesNative.EvWritten, 202, 2, saveSeq: 200, unix: 1002));
        DiskAnswers();
        Written();
        DiskAsBefore();
        Assert.Equal(DataMatch.Exact, _h.Restart(2, new FakeInstanceWorld()));
        lock (_ops) Assert.Contains(_ops, o => o.Op == "list" && o.Thread != Environment.CurrentManagedThreadId);   // it did prune
    }
}
