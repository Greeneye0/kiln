// SPDX-License-Identifier: MIT
// Undo, redo, prop removal and Release can ask protected zones and player bases first (Kiln 1.0, BuildHistoryOptions):
// all of it before the first write, each part again before its own write, and a refusal, a cancellation or an exception
// midway keeps the entry's rest for the next run. Water parts are in BuildHistoryZoneWaterTests.cs. The zones are the
// test's own, behind Build.OfflineSiteDenial; player bases are FakeBuildTable.WaterBases.
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

/// <summary>Protected zones for one test: world boxes that deny some actions, and every question asked.</summary>
internal sealed class TestZones : IDisposable
{
    internal readonly List<(EntityId Actor, WorldPosition Low, WorldPosition High, GameplayActions Actions)> Asked = [];
    private readonly List<(uint Id, WorldPosition Low, WorldPosition High, GameplayActions Actions)> _zones = [];
    internal uint? Always;

    internal TestZones() => Build.OfflineSiteDenial = Ask;

    internal void Add(uint id, WorldPosition low, WorldPosition high,
        GameplayActions actions = GameplayActions.Build | GameplayActions.Terraform | GameplayActions.Break) =>
        _zones.Add((id, low, high, actions));
    internal void Clear() => _zones.Clear();

    private uint Ask(EntityId actor, WorldPosition low, WorldPosition high, GameplayActions actions)
    {
        Asked.Add((actor, low, high, actions));
        if (Always is { } a) return a;
        foreach (var z in _zones)
            if ((z.Actions & actions) != 0 && high.X > z.Low.X && low.X < z.High.X && high.Y > z.Low.Y && low.Y < z.High.Y
                && high.Z > z.Low.Z && low.Z < z.High.Z)
                return z.Id;
        return 0;
    }

    public void Dispose() => Build.OfflineSiteDenial = null;
}

[Collection(nameof(BuildGuardTests))]
public sealed class BuildHistoryZoneTests
{
    // actors 95200-95299: Build's history lives for the process
    private static BuildOptions As(uint actor) => new() { Actor = new EntityId(actor) };
    private static BuildHistoryOptions Zoned(uint actor) => new() { Actor = new EntityId(actor), RespectZones = true };

    private static readonly CellBox A = new(64, 104, 64, 2, 1, 1);       // world x 32..33, y 52..52.5, z 32..32.5
    private static readonly CellBox B = new(96, 104, 64, 2, 1, 1);       // world x 48..49
    private static readonly CellBox Big = new(64, 104, 64, 16, 16, 32);  // 8192 cells, 16 blocks
    private static readonly WorldPosition Placed = new(60.25, 52.25, 60.25), Taken = new(70.25, 52.25, 70.25);

    private static KilnHarness Start(int cellsPerTick = 8192)
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = cellsPerTick, MinimumTicksPerSecond = 0 }));
        return kiln;
    }

    private static void Fill(KilnHarness kiln, CellBox box, byte material, BuildOptions options) =>
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Of(material), (int)box.Count).ToArray(), options));

    private static int Count(KilnHarness kiln, CellBox box, Voxel v) => kiln.Run(() => Build.Read(box)).Count(x => x == v);

    private static void Base(uint altar, WorldPosition center, float half) =>
        FakeBuildTable.WaterBases = [.. FakeBuildTable.WaterBases, new(new(altar), center, new Vector3(half, half, half), false)];

    // One entry of the actor: cells at A and B, a prop placed at Placed and a prop removed from Taken.
    private static (EntityId Placed, EntityId Taken) Entry(KilnHarness kiln, uint actor)
    {
        var taken = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), Taken, options: new BuildOptions { Journal = false }));
        return kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(actor));
            Build.Write(A, [Voxel.Of(2), Voxel.Of(2)], tx.Options);
            Build.Write(B, [Voxel.Of(3), Voxel.Of(3)], tx.Options);
            var placed = Build.PlaceProp(Guid.NewGuid(), Placed, options: tx.Options);
            Assert.True(Build.RemoveProp(taken, tx.Options));
            return (placed, taken);
        });
    }

    private static void AssertUntouched(KilnHarness kiln, uint actor, EntityId placed)
    {
        Assert.Equal(2, Count(kiln, A, Voxel.Of(2)));
        Assert.Equal(2, Count(kiln, B, Voxel.Of(3)));
        Assert.NotNull(kiln.Run(() => Build.Prop(placed)));
        Assert.Empty(kiln.Run(() => Build.Props(new WorldPosition(69, 51, 69), new WorldPosition(71, 54, 71), PropFilter.All)));
        Assert.Single(Build.History($"player:{actor}"));
        Assert.Empty(Build.RedoHistory($"player:{actor}"));
    }

    [Theory]
    [InlineData(95201, "cells", 48.0, 49.0, 52.0, 32.0)]
    [InlineData(95202, "placed", 60.0, 60.5, 52.0, 60.0)]
    [InlineData(95203, "removed", 70.0, 70.5, 52.0, 70.0)]
    public async Task A_zone_over_any_one_part_refuses_the_undo_before_the_first_write(uint actor, string part, double x0,
        double x1, double y, double z)
    {
        using var kiln = Start();
        using var zones = new TestZones();
        var (placed, _) = Entry(kiln, actor);
        zones.Add(7, new(x0 + .1, y + .1, z + .1), new(x1 - .1, y + .4, z + .4));
        FakeBuildTable.ResetCounts();

        var undo = await kiln.Run(() => Build.UndoWith($"player:{actor}", null, Zoned(actor)));

        Assert.NotNull(undo);
        Assert.Equal((BuildRefusal.Zone, 7u), (undo!.Refusal, undo.Zone));
        Assert.False(undo.Complete);
        Assert.Contains("zone 7", undo.Reason);
        Assert.Equal((0L, 0, 0), (undo.CellsRestored, undo.PropsRemoved, undo.PropsRestored));
        var at = Assert.NotNull(undo.RefusedAt);
        Assert.Equal(part switch { "cells" => B, _ => new CellBox((int)(x0 * 2), 104, (int)(z * 2), 1, 1, 1) }, at);
        Assert.Equal(0, FakeBuildTable.Commits);
        AssertUntouched(kiln, actor, placed);

        zones.Clear();
        var again = await kiln.Run(() => Build.UndoWith($"player:{actor}", null, Zoned(actor)));
        Assert.True(again!.Complete, again.Reason);
        Assert.Equal(BuildRefusal.None, again.Refusal);
        Assert.Null(again.RefusedAt);
        Assert.Equal((4L, 1, 1), (again.CellsRestored, again.PropsRemoved, again.PropsRestored));
    }

    [Fact]
    public async Task The_old_calls_and_options_without_RespectZones_ask_nothing_and_undo_as_before()
    {
        using var kiln = Start();
        using var zones = new TestZones { Always = 9 };
        const string owner = "player:95204";
        Fill(kiln, A, 2, As(95204));
        // the released methods keep one overload each (the new forms have names of their own), so their method groups
        // and each of these calls compile as they did and mean the same
        var undoGroup = Build.Undo;
        var redoGroup = Build.Redo;
        var entryGroup = Build.UndoEntry;
        var releaseGroup = Build.Release;
        Assert.All(new Delegate[] { undoGroup, redoGroup, entryGroup, releaseGroup }, Assert.NotNull);
        var a = await kiln.Run(() => Build.Undo(owner, null));
        var b = await kiln.Run(() => Build.Redo(owner));
        var entry = Assert.Single(Build.History(owner));
        var c = await kiln.Run(() => Build.UndoEntry(entry.Id));
        var d = await kiln.Run(() => Build.Redo(owner, null));
        var e = await kiln.Run(() => Build.UndoEntry(Build.History(owner)[0].Id, null));
        Fill(kiln, B, 3, new BuildOptions());  // the calling mod's own ("kiln" here), which Undo(null) reverts
        var f = await kiln.Run(() => Build.Undo(null));
        var g = await kiln.Run(() => Build.Redo(null));
        Assert.All(new[] { a, b, c, d, e, f, g }, r => Assert.True(r!.Complete, r.Reason));
        Assert.All(new[] { a, b, c, d, e, f, g }, r => Assert.Equal(2, r!.CellsRestored));
        var h = await kiln.Run(() => Build.RedoWith(owner, null, new BuildHistoryOptions { Actor = new(95204) }));
        var i = await kiln.Run(() => Build.UndoWith(owner, null, new BuildHistoryOptions()));
        Assert.True(h!.Complete && i!.Complete);
        Assert.Empty(zones.Asked);
    }

    [Fact]
    public async Task Null_options_are_refused()
    {
        using var kiln = Start();
        await Assert.ThrowsAsync<ArgumentNullException>(() => kiln.Run(() => Build.UndoWith("player:95205", null, null!)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => kiln.Run(() => Build.RedoWith("player:95205", null, null!)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => kiln.Run(() => Build.UndoEntryWith(1, null, null!)));
        Assert.Throws<ArgumentNullException>(() => kiln.Run(() => Build.CheckUndo(1, null!)));
    }

    [Fact]
    public async Task A_zone_that_appears_midway_stops_the_run_and_the_next_one_finishes_it()
    {
        using var kiln = Start(cellsPerTick: 2048);
        using var zones = new TestZones();
        const string owner = "player:95206";
        Fill(kiln, Big, 3, As(95206));
        var task = kiln.Run(() => Build.UndoWith(owner, null, Zoned(95206)));
        Assert.False(task.IsCompleted);
        zones.Add(5, new(0, 0, 0), new(100, 100, 100));
        kiln.StepUntil(() => task.IsCompleted, 10);
        var stopped = (await task)!;
        Assert.Equal((BuildRefusal.Zone, 5u), (stopped.Refusal, stopped.Zone));
        Assert.False(stopped.Complete);
        Assert.Equal(2048, stopped.CellsRestored);
        Assert.NotNull(stopped.RefusedAt);
        Assert.Equal(6144, Count(kiln, Big, Voxel.Of(3)));
        Assert.Single(Build.History(owner));
        Assert.Empty(Build.RedoHistory(owner));

        zones.Clear();
        var task2 = kiln.Run(() => Build.UndoWith(owner, null, Zoned(95206)));
        kiln.StepUntil(() => task2.IsCompleted, 10);
        var finished = (await task2)!;
        Assert.True(finished.Complete, finished.Reason);
        Assert.Equal(8192, finished.CellsRestored);
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
        var redo = kiln.Run(() => Build.Redo(owner));
        kiln.StepUntil(() => redo.IsCompleted, 10);
        Assert.Equal(8192, (await redo)!.CellsRestored);  // one redo brings back both parts
        Assert.Equal(8192, Count(kiln, Big, Voxel.Of(3)));
    }

    [Fact]
    public async Task An_undecided_or_unavailable_zone_answer_refuses()
    {
        using var kiln = Start();
        const string owner = "player:95207";
        Fill(kiln, A, 2, As(95207));
        using (new TestZones { Always = uint.MaxValue })
        {
            var undo = (await kiln.Run(() => Build.UndoWith(owner, null, Zoned(95207))))!;
            Assert.Equal((BuildRefusal.Zone, uint.MaxValue), (undo.Refusal, undo.Zone));
            Assert.Contains("could not be checked", undo.Reason);
        }
        // no hook and no zone check on this server: kiln.gameplay cannot answer
        FakeZoneBox.Remove();
        var none = (await kiln.Run(() => Build.UndoWith(owner, null, Zoned(95207))))!;
        Assert.Equal((BuildRefusal.Zone, uint.MaxValue), (none.Refusal, none.Zone));
        Assert.Equal(2, Count(kiln, A, Voxel.Of(2)));
        Assert.Single(Build.History(owner));
    }

    [Fact]
    public async Task The_questions_are_the_forward_edits_and_one_centimetre_smaller()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        Entry(kiln, 95208);
        Assert.Empty(zones.Asked);
        var undo = (await kiln.Run(() => Build.UndoWith("player:95208", null, Zoned(95208))))!;
        Assert.True(undo.Complete, undo.Reason);
        Assert.All(zones.Asked, q => Assert.Equal(new EntityId(95208), q.Actor));
        void Asked(GameplayActions actions, double x0, double y0, double z0, double x1, double y1, double z1) =>
            Assert.Contains(zones.Asked, q => q.Actions == actions
                && Math.Abs(q.Low.X - (x0 + .01)) < 1e-9 && Math.Abs(q.Low.Y - (y0 + .01)) < 1e-9 && Math.Abs(q.Low.Z - (z0 + .01)) < 1e-9
                && Math.Abs(q.High.X - (x1 - .01)) < 1e-9 && Math.Abs(q.High.Y - (y1 - .01)) < 1e-9 && Math.Abs(q.High.Z - (z1 - .01)) < 1e-9);
        Asked(GameplayActions.Build | GameplayActions.Terraform, 32, 52, 32, 33, 52.5, 32.5);  // the changed cells at A
        Asked(GameplayActions.Build | GameplayActions.Terraform, 48, 52, 32, 49, 52.5, 32.5);  // and at B
        Asked(GameplayActions.Break, 59.75, 51.75, 59.75, 60.75, 52.75, 60.75);               // the placed prop goes
        Asked(GameplayActions.Build, 69.75, 51.75, 69.75, 70.75, 52.75, 70.75);               // the removed one comes back
        Assert.Equal(3, zones.Asked.Select(q => q.Actions).Distinct().Count());
    }

    [Fact]
    public async Task Ground_between_the_parts_is_not_a_refusal_however_many_parts_are_joined()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        const string owner = "player:95209";
        // 200 single cells, two cells apart along x: joined boxes (at most 64) cover the gaps too
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(95209));
            for (var i = 0; i < 200; i++) Build.Write(new CellBox(64 + 2 * i, 104, 64, 1, 1, 1), [Voxel.Of(2)], tx.Options);
        });
        zones.Add(4, new(32.6, 52.1, 32.1), new(32.9, 52.4, 32.4));  // cell 65, a gap between the first two parts
        var check = kiln.Run(() => Build.CheckUndo(Build.History(owner)[0].Id, Zoned(95209)));
        Assert.True(check.Ok, check.Reason);
        var undo = kiln.Run(() => Build.UndoWith(owner, null, Zoned(95209)));
        kiln.StepUntil(() => undo.IsCompleted, 10);
        Assert.True((await undo)!.Complete, undo.Result!.Reason);
    }

    [Fact]
    public void Thousands_of_patches_are_asked_about_in_joined_boxes_before_the_first_write()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        const string owner = "player:95210";
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(95210));
            // 4096 patches of 8 cells each: a 16 x 16 x 16 block of 2 x 2 x 2 boxes, written apart as a paste's slices are
            for (var z = 0; z < 16; z++)
            for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
                Build.Write(new CellBox(64 + 2 * x, 104 + 2 * y, 64 + 2 * z, 2, 2, 2), Enumerable.Repeat(Voxel.Of(2), 8).ToArray(), tx.Options);
        });
        var id = Build.History(owner)[0].Id;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var check = kiln.Run(() => Build.CheckUndo(id, Zoned(95210)));
        clock.Stop();
        Assert.True(check.Ok, check.Reason);
        Assert.InRange(zones.Asked.Count, 1, 64);
        TestContext.Current.TestOutputHelper?.WriteLine($"zone check of 4096 patches: {zones.Asked.Count} questions, {clock.Elapsed.TotalMilliseconds:0.0} ms");

        // the undo itself asks each slice again right before writing it
        zones.Asked.Clear();
        clock.Restart();
        var undo = kiln.Run(() => Build.UndoWith(owner, null, Zoned(95210)));
        kiln.StepUntil(() => undo.IsCompleted, 20);
        clock.Stop();
        Assert.True(undo.Result!.Complete, undo.Result.Reason);
        Assert.InRange(zones.Asked.Count, 4097, 4096 + 64);
        TestContext.Current.TestOutputHelper?.WriteLine($"its undo: {zones.Asked.Count} questions, {clock.Elapsed.TotalMilliseconds:0.0} ms");
    }

    [Fact]
    public void A_zone_in_a_gap_costs_only_the_parts_of_the_joined_boxes_it_is_in()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        const string owner = "player:95230";
        kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(95230));
            // 4096 patches of 8 cells, two cells of nothing between them
            for (var z = 0; z < 16; z++)
            for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
                Build.Write(new CellBox(64 + 4 * x, 104 + 4 * y, 64 + 4 * z, 2, 2, 2), Enumerable.Repeat(Voxel.Of(2), 8).ToArray(), tx.Options);
        });
        var id = Build.History(owner)[0].Id;
        zones.Add(9, new(33.1, 53.1, 33.1), new(33.9, 53.9, 33.9));  // cells 66..67: between patches on every axis
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var check = kiln.Run(() => Build.CheckUndo(id, Zoned(95230)));
        clock.Stop();
        Assert.True(check.Ok, check.Reason);
        Assert.InRange(zones.Asked.Count, 2, 1500);
        TestContext.Current.TestOutputHelper?.WriteLine($"with a zone in a gap: {zones.Asked.Count} questions, {clock.Elapsed.TotalMilliseconds:0.0} ms");
    }

    [Fact]
    public async Task A_base_the_permission_refuses_refuses_before_the_first_write_and_names_its_altar()
    {
        using var kiln = Start();
        const string owner = "player:95211";
        var (placed, _) = Entry(kiln, 95211);
        Base(700, new(48.5, 52.25, 32.25), .2f);    // over B
        Base(701, new(200, 52, 200), 5);            // nothing of the entry is near it
        var asked = new List<uint>();
        var options = new BuildHistoryOptions { BasePermission = b => { asked.Add(b.Altar.Value); return false; } };
        FakeBuildTable.ResetCounts();
        var undo = (await kiln.Run(() => Build.UndoWith(owner, null, options)))!;
        Assert.Equal((BuildRefusal.Base, 700u), (undo.Refusal, undo.Zone));
        Assert.Equal(B, undo.RefusedAt);
        Assert.Contains("altar 700", undo.Reason);
        Assert.Equal([700u], asked);
        Assert.Equal(0, FakeBuildTable.Commits);
        AssertUntouched(kiln, 95211, placed);

        var allowed = (await kiln.Run(() => Build.UndoWith(owner, null, options with { BasePermission = _ => true })))!;
        Assert.True(allowed.Complete, allowed.Reason);
    }

    [Fact]
    public async Task Without_a_permission_a_reversal_writes_inside_bases_as_before()
    {
        using var kiln = Start();
        const string owner = "player:95212";
        Fill(kiln, A, 2, As(95212));
        Base(702, new(32.5, 52.25, 32.25), 2);
        var undo = (await kiln.Run(() => Build.UndoWith(owner, null, new BuildHistoryOptions { RespectZones = false })))!;
        Assert.True(undo.Complete, undo.Reason);
    }

    [Fact]
    public async Task A_base_that_appears_midway_stops_the_run()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95213";
        Fill(kiln, Big, 3, As(95213));
        var options = new BuildHistoryOptions { BasePermission = _ => false };
        var task = kiln.Run(() => Build.UndoWith(owner, null, options));
        Base(703, new(36, 56, 40), 20);
        kiln.StepUntil(() => task.IsCompleted, 10);
        var stopped = (await task)!;
        Assert.Equal((BuildRefusal.Base, 703u), (stopped.Refusal, stopped.Zone));
        Assert.Equal(2048, stopped.CellsRestored);
        Assert.Single(Build.History(owner));
    }

    [Fact]
    public async Task An_exception_from_the_permission_faults_the_task_and_the_next_run_goes_on()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95214";
        Fill(kiln, Big, 3, As(95214));
        var fail = false;
        var options = new BuildHistoryOptions { BasePermission = _ => fail ? throw new InvalidOperationException("mine") : true };
        Base(704, new(36, 56, 40), 20);
        var task = kiln.Run(() => Build.UndoWith(owner, null, options));
        fail = true;
        kiln.StepUntil(() => task.IsCompleted, 10);
        Assert.Equal("mine", (await Assert.ThrowsAsync<InvalidOperationException>(() => task)).Message);
        Assert.Equal(6144, Count(kiln, Big, Voxel.Of(3)));
        fail = false;
        var next = kiln.Run(() => Build.UndoWith(owner, null, options));
        kiln.StepUntil(() => next.IsCompleted, 10);
        Assert.True((await next)!.Complete, next.Result!.Reason);
        Assert.Equal(8192, next.Result!.CellsRestored);
    }

    [Theory]
    [InlineData(1)]  // before anything is written
    [InlineData(2)]  // right before the write
    public void A_permission_that_ends_its_own_mod_ends_the_run(int at)
    {
        using var kiln = Start();
        var actor = 95225u + (uint)at;
        Fill(kiln, A, 2, As(actor));
        var mod = kiln.Load<TerrainFixture>(new ModManifest("history-ends-itself"));
        kiln.Step(2);
        Base(778, new(32.5, 52.25, 32.25), 2);
        var asked = 0;
        var options = new BuildHistoryOptions { BasePermission = _ => { if (++asked == at) kiln.Unload(mod, checkCollected: false); return true; } };
        var task = kiln.As(mod, () => Build.UndoWith($"player:{actor}", null, options));
        kiln.Step(3);
        Assert.Equal(at, asked);
        Assert.Equal(2, Count(kiln, A, Voxel.Of(2)));  // nothing was written
        Assert.Single(Build.History($"player:{actor}"));
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
        if (at == 1) Assert.Null(task.Result);
        else Assert.Equal(BuildRefusal.Base, task.Result!.Refusal);
    }

    [Fact]
    public async Task The_permission_is_dropped_when_its_mod_unloads_and_no_base_is_written_after()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95215";
        Fill(kiln, Big, 3, As(95215));
        var mod = kiln.Load<TerrainFixture>(new ModManifest("history-bases"));
        kiln.Step(2);
        var asked = 0;
        // the box's last slices lie in the base; its first one does not
        Base(705, new(36, 56, 47), 2);
        var task = kiln.As(mod, () => Build.UndoWith(owner, null, new BuildHistoryOptions { BasePermission = _ => { asked++; return true; } }));
        var before = asked;
        kiln.Unload(mod, checkCollected: false);
        kiln.Step(10);  // (the mod's own task never completes: its scheduler is gone)
        Assert.False(task.IsFaulted, task.Exception?.ToString());
        Assert.Equal(before, asked);  // not called after the unload
        var left = Count(kiln, Big, Voxel.Of(3));
        Assert.True(left > 0 && left < 8192, $"{left}");  // it stopped at the base
        Assert.Single(Build.History(owner));
        var rest = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.True(rest.Complete, rest.Reason);
        Assert.Equal(0, Count(kiln, Big, Voxel.Of(3)));
        Assert.Empty(Build.History(owner));
    }

    [Fact]
    public void The_options_name_what_they_ask_for()
    {
        Assert.Equal("undo/redo", new BuildHistoryOptions().DisplayName);
        Assert.Equal("undo/redo for entity 7, respecting zones, checking bases, 64 cells a tick, 0.5 ms a tick",
            (Zoned(7) with { BasePermission = _ => true, CellsPerTick = 64, MillisecondsPerTick = 0.5 }).DisplayName);
    }

    [Fact]
    public async Task CheckUndo_answers_what_the_run_would_and_writes_nothing()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        const string owner = "player:95216";
        var (placed, _) = Entry(kiln, 95216);
        var id = Build.History(owner)[0].Id;
        FakeBuildTable.ResetCounts();

        var ok = kiln.Run(() => Build.CheckUndo(id, Zoned(95216)));
        Assert.Equal((true, true, false), (ok.Ok, ok.Found, ok.Redo));
        Assert.Null(ok.Reason);
        Assert.Null(ok.RefusedAt);
        Assert.False(string.IsNullOrEmpty(ok.DisplayName));

        zones.Add(7, new(48.1, 52.1, 32.1), new(48.9, 52.4, 32.4));
        var no = kiln.Run(() => Build.CheckUndo(id, Zoned(95216)));
        Assert.Equal((false, BuildRefusal.Zone, 7u), (no.Ok, no.Refusal, no.Zone));
        Assert.Equal(B, no.RefusedAt);
        Assert.Contains("zone 7", no.Reason);
        Assert.True(kiln.Run(() => Build.CheckUndo(id, new BuildHistoryOptions { Actor = new(95216) })).Ok);

        zones.Clear();
        Base(706, new(70.25, 52.25, 70.25), .2f);
        var bases = kiln.Run(() => Build.CheckUndo(id, new BuildHistoryOptions { BasePermission = _ => false }));
        Assert.Equal((BuildRefusal.Base, 706u), (bases.Refusal, bases.Zone));

        var unknown = kiln.Run(() => Build.CheckUndo(long.MaxValue, Zoned(95216)));
        Assert.Equal((false, false), (unknown.Ok, unknown.Found));
        Assert.Contains("no entry", unknown.Reason);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Equal(BuildRefusal.Canceled, kiln.Run(() => Build.CheckUndo(id, new BuildHistoryOptions { CancellationToken = canceled.Token })).Refusal);

        Assert.Equal(0, FakeBuildTable.Commits);
        AssertUntouched(kiln, 95216, placed);

        FakeBuildTable.WaterBases = [];
        await kiln.Run(() => Build.Undo(owner));
        var redo = kiln.Run(() => Build.CheckUndo(id, Zoned(95216)));
        Assert.Equal((true, true), (redo.Ok, redo.Redo));
        zones.Add(8, new(60.1, 52.1, 60.1), new(60.4, 52.4, 60.4));  // the redo puts the placed prop back there
        var redoRefused = kiln.Run(() => Build.CheckUndo(id, Zoned(95216)));
        Assert.Equal((BuildRefusal.Zone, 8u), (redoRefused.Refusal, redoRefused.Zone));
    }

    [Fact]
    public async Task A_token_canceled_before_the_turn_writes_nothing()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95217";
        Fill(kiln, Big, 3, As(95217));
        using var cancel = new CancellationTokenSource();
        var first = kiln.Run(() => Build.Undo("player:95217"));
        var queued = kiln.Run(() => Build.RedoWith(owner, null, new BuildHistoryOptions { CancellationToken = cancel.Token }));
        cancel.Cancel();
        kiln.StepUntil(() => first.IsCompleted && queued.IsCompleted, 20);
        Assert.True((await first)!.Complete);
        var result = (await queued)!;
        Assert.Equal((BuildRefusal.Canceled, 0L, false), (result.Refusal, result.CellsRestored, result.Complete));
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
        Assert.Single(Build.RedoHistory(owner));

        var already = (await kiln.Run(() => Build.RedoWith(owner, null, new BuildHistoryOptions { CancellationToken = cancel.Token })))!;
        Assert.Equal((BuildRefusal.Canceled, 0L), (already.Refusal, already.CellsRestored));
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
    }

    [Fact]
    public async Task A_token_canceled_midway_stops_the_run_without_throwing_and_the_next_run_goes_on()
    {
        using var kiln = Start(cellsPerTick: 2048);
        const string owner = "player:95218";
        Fill(kiln, Big, 3, As(95218));
        using var cancel = new CancellationTokenSource();
        var task = kiln.Run(() => Build.UndoWith(owner, null, new BuildHistoryOptions { CancellationToken = cancel.Token }));
        kiln.Step();
        cancel.Cancel();
        kiln.StepUntil(() => task.IsCompleted, 10);
        var stopped = (await task)!;
        Assert.Equal((BuildRefusal.Canceled, 4096L, false), (stopped.Refusal, stopped.CellsRestored, stopped.Complete));
        Assert.Contains("canceled", stopped.Reason);
        Assert.Null(stopped.RefusedAt);
        Assert.Single(Build.History(owner));
        var next = kiln.Run(() => Build.Undo(owner));
        kiln.StepUntil(() => next.IsCompleted, 10);
        Assert.True((await next)!.Complete, next.Result!.Reason);
        Assert.Equal(8192, next.Result!.CellsRestored);
        Assert.Equal(8192, Count(kiln, Big, Voxel.Air));
    }

    // Out of memory (or any exception) in the middle of a step: what was written is in the reversal's record already.
    [Fact]
    public async Task A_write_that_fails_midway_keeps_what_it_wrote_for_the_next_run_and_the_redo()
    {
        using var kiln = Start();
        const string owner = "player:95219";
        Fill(kiln, A, 2, As(95219));
        FakeBuildTable.FailAfterFirstCell = true;  // the writer changes one cell and then fails
        await Assert.ThrowsAsync<BuildException>(() => kiln.Run(() => Build.Undo(owner)));
        Assert.Equal(1, Count(kiln, A, Voxel.Air));
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.Equal(2, Count(kiln, A, Voxel.Air));
        Assert.True(undo.Complete, undo.Reason);
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.True(redo.Complete, redo.Reason);
        Assert.Equal(2, Count(kiln, A, Voxel.Of(2)));  // both parts
    }

    [Fact]
    public async Task Out_of_memory_after_a_prop_was_put_back_keeps_it_for_the_next_run_and_the_redo()
    {
        using var kiln = Start();
        const string owner = "player:95220";
        var template = Guid.NewGuid();
        var one = kiln.Run(() => Build.PlaceProp(template, Taken, options: new BuildOptions { Journal = false }));
        FakeBuildTable.ScaleProp(one, 2);  // a scale of its own: put back through KeepScale, which runs after the placement
        kiln.Capabilities.Override("build.prop_scale", true);
        kiln.Run(() => Assert.True(Build.RemoveProp(one, As(95220))));
        var keep = Build.KeepScale;
        try
        {
            Build.KeepScale = static (_, _, _) => throw new OutOfMemoryException("injected");
            await Assert.ThrowsAsync<OutOfMemoryException>(() => kiln.Run(() => Build.Undo(owner)));
        }
        finally { Build.KeepScale = keep; }
        var put = FakeBuildTable.LastPlaced;
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.Equal(put, FakeBuildTable.LastPlaced);  // not put back a second time
        Assert.Equal(1, undo.PropsRestored);
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.Equal(1, redo.PropsRemoved);
        Assert.Null(kiln.Run(() => Build.Prop(put)));
    }

    [Fact]
    public async Task A_removal_whose_answer_is_lost_is_still_recorded()
    {
        using var kiln = Start();
        const string owner = "player:95221";
        var (a, b) = kiln.Run(() =>
        {
            using var tx = Build.BeginTransaction(As(95221));
            return (Build.PlaceProp(Guid.NewGuid(), Placed, options: tx.Options),
                Build.PlaceProp(Guid.NewGuid(), Taken, options: tx.Options));
        });
        FakeBuildTable.FailRemoveAfter = 1;  // the second removal happens and then answers an error
        await Assert.ThrowsAsync<BuildException>(() => kiln.Run(() => Build.Undo(owner)));
        Assert.Null(kiln.Run(() => Build.Prop(a)));
        Assert.Null(kiln.Run(() => Build.Prop(b)));
        var undo = (await kiln.Run(() => Build.Undo(owner)))!;
        Assert.Equal(2, undo.PropsRemoved);
        var redo = (await kiln.Run(() => Build.Redo(owner)))!;
        Assert.Equal(2, redo.PropsRestored);
    }

    // ---- removing a prop ----

    [Fact]
    public void RemoveProp_with_RespectZones_asks_for_breaking_and_leaves_a_protected_prop()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        var prop = kiln.Run(() => Build.PlaceProp(Guid.NewGuid(), Placed, options: new BuildOptions { Journal = false }));
        zones.Add(3, new(60.1, 52.1, 60.1), new(60.4, 52.4, 60.4), GameplayActions.Break);
        var options = new BuildOptions { Actor = new(95222), Flags = BuildFlags.RespectZones };

        var refused = kiln.Run(() => Build.TryRemoveProp(prop, options));
        Assert.Equal((false, PropRemoveRefusal.Zone, 3u), (refused.Ok, refused.Refusal, refused.Zone));
        Assert.Contains("zone 3", refused.Reason);
        Assert.False(kiln.Run(() => Build.RemoveProp(prop, options)));
        Assert.NotNull(kiln.Run(() => Build.Prop(prop)));
        Assert.Empty(Build.History("player:95222"));
        var q = zones.Asked[0];
        Assert.Equal((new EntityId(95222), GameplayActions.Break), (q.Actor, q.Actions));
        Assert.Equal((59.76, 60.74), (Math.Round(q.Low.X, 6), Math.Round(q.High.X, 6)));

        zones.Asked.Clear();
        kiln.Run(() =>
        {
            using var on = Events.On<BuildEditingEvent>(e => e.Canceled = true);
            Assert.Equal(PropRemoveRefusal.Canceled, Build.TryRemoveProp(prop, options).Refusal);
        });
        Assert.Empty(zones.Asked);  // asked after the editing event, as the other edits are

        zones.Always = uint.MaxValue;
        var unknown = kiln.Run(() => Build.TryRemoveProp(prop, options));
        Assert.Equal((PropRemoveRefusal.Zone, uint.MaxValue), (unknown.Refusal, unknown.Zone));
        Assert.Contains("could not be checked", unknown.Reason);

        // without the flag nothing is asked and the prop goes, as before
        zones.Asked.Clear();
        Assert.True(kiln.Run(() => Build.RemoveProp(prop, new BuildOptions { Actor = new(95222) })));
        Assert.Empty(zones.Asked);
    }

    [Fact]
    public async Task What_a_permission_changes_while_it_is_asked_is_a_later_change()
    {
        using var kiln = Start();
        Base(777, new(32.5, 52.25, 32.25), 2);
        kiln.Run(() => Build.Write(A, [Voxel.Of(2), Voxel.Of(2)], As(95224)));
        var asked = 0;
        var options = new BuildHistoryOptions
        {
            // the second question comes right before the write
            BasePermission = _ => { if (++asked == 2) Build.Write(A with { SizeX = 1 }, [Voxel.Of(9)], new() { Journal = false }); return true; },
        };
        var undo = (await kiln.Run(() => Build.UndoWith("player:95224", null, options)))!;
        Assert.Equal(2, asked);
        Assert.Equal((1L, 1L, false), (undo.CellsRestored, undo.CellsKept, undo.Complete));
        Assert.Equal(Voxel.Of(9), FakeBuildTable.Get(A.Min));
        Assert.Equal(Voxel.Air, FakeBuildTable.Get(A.Min with { X = A.X + 1 }));
        var redo = (await kiln.Run(() => Build.Redo("player:95224")))!;
        Assert.Equal(1, redo.CellsRestored);
        Assert.Equal(Voxel.Of(9), FakeBuildTable.Get(A.Min));
    }

    // ---- Release ----

    [Fact]
    public void Release_with_RespectZones_asks_about_the_whole_chunks_it_forgets()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        // beside the box, in the same 16 m chunk (x 32..48, y 48..64, z 32..48)
        zones.Add(8, new(44, 50, 44), new(45, 51, 45), GameplayActions.Terraform);
        var options = new BuildOptions { Actor = new(95225), Flags = BuildFlags.RespectZones };
        var refused = kiln.Run(() => Build.ReleaseWith(A, options));
        Assert.Equal((BuildRefusal.Zone, 8u, A), (refused.Refusal, refused.Zone, refused.Box));
        Assert.Equal(0, FakeBuildTable.ReleaseCalls);
        zones.Clear();
        zones.Add(9, new(48.5, 50, 44), new(49, 51, 45), GameplayActions.Terraform);  // the next chunk
        Assert.True(kiln.Run(() => Build.ReleaseWith(A, options)).Ok);
    }

    [Fact]
    public void Release_with_RespectZones_asks_for_terraforming_and_refuses_the_whole_box()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        zones.Add(6, new(32.1, 52.1, 32.1), new(32.4, 52.4, 32.4), GameplayActions.Terraform);
        var options = new BuildOptions { Actor = new(95223), Flags = BuildFlags.RespectZones };

        var refused = kiln.Run(() => Build.ReleaseWith(A, options));
        Assert.Equal((false, BuildRefusal.Zone, 6u, 0L), (refused.Ok, refused.Refusal, refused.Zone, refused.Chunks));
        Assert.Contains("zone 6", refused.Reason);
        Assert.False(string.IsNullOrEmpty(refused.DisplayName));
        Assert.Equal(0, FakeBuildTable.ReleaseCalls);
        Assert.Equal(GameplayActions.Terraform, Assert.Single(zones.Asked).Actions);

        zones.Clear();
        var released = kiln.Run(() => Build.ReleaseWith(A, options));
        Assert.Equal((true, 3L), (released.Ok, released.Chunks));
        Assert.Null(released.Reason);

        zones.Add(6, new(32.1, 52.1, 32.1), new(32.4, 52.4, 32.4));
        zones.Asked.Clear();
        Assert.Equal(3, kiln.Run(() => Build.ReleaseWith(A, new BuildOptions())).Chunks);  // no flag, no question
        Assert.Equal(3, kiln.Run(() => Build.Release(A)));
        Assert.Empty(zones.Asked);

        // a dry run releases nothing and was not refused, as BuildResult has it
        var calls = FakeBuildTable.ReleaseCalls;
        var dry = kiln.Run(() => Build.ReleaseWith(A, new BuildOptions { Flags = BuildFlags.DryRun }));
        Assert.Equal((true, BuildRefusal.DryRun, 0L), (dry.Ok, dry.Refusal, dry.Chunks));
        Assert.Null(dry.Reason);
        Assert.Equal(calls, FakeBuildTable.ReleaseCalls);
    }
}
