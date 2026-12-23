// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed partial class WaterTests
{
    private static readonly CellBox Box = new(64, 104, 64, 1, 2, 1);

    private sealed class Fake : IWaterWrites, IWaterWorld
    {
        internal readonly Dictionary<CellPos, ushort> Wet = new();
        internal readonly List<string> Calls = new();
        internal bool Loaded = true;
        internal string Denial = "";
        internal Func<CellBox, string>? DenyBox;
        internal int Waits, Keeps, UnloadedWrites, ExtraWaterOnAdd;
        // The game's Add reports what it was asked for; the cells read back this much less (kw-lab: a filled basin's top
        // cell read 248 of 256 units after the game reported every cell added).
        internal int ShortOnAdd;
        internal WaterStatus RetryStatus = WaterStatus.ChunkNotLoaded;
        internal Action? WaterWriting;
        internal Action? AfterRemove;  // runs when a removal has changed the water, before it answers
        internal bool ReadBackFails;
        // The game's add answers Ok and takes nothing, as it does for some ticks after the cells under it were cut.
        internal Func<bool>? TakesNothing;
        // The ticks for which the add takes nothing into a cell that was just cut (FakeBuildTable.CutAt); 0: never.
        internal int Blind;
        // NextTick waits for the harness's next step, so that time passes; else it has passed already.
        internal bool Ticking;
        // The step of each add.
        internal readonly List<ulong> AddedAt = new();
        // The game's Remove lowers a column's surface, whatever cell it aims at (kw-lab, server 27054986).
        internal bool ColumnRemove;
        // The game's Add puts nothing into a solid cell: it tries the cell above, and stacks past one it meets on the way up.
        internal bool Solids;
        internal readonly List<double> Radii = new();
        internal Action? Waiting;
        internal Task? WaitTask;
        internal Func<Task>? NextTickWith;
        internal Func<CellBox, string?>? SampleRefusal;
        internal Func<CellBox, WaterOptions, string>? CheckWith;
        internal readonly List<(double X, double Z)> Clears = new();
        public bool Available => true;
        public VoxelGrid Grid => new(.5, default, 20480, 20480, 256, 0);
        public bool IsLoaded(CellBox box) => Loaded;
        public Voxel[] Read(CellBox box) => !Loaded ? throw new BuildException("the voxel tiles are not loaded", BuildNative.Unavailable)
            : Enumerable.Range(0, box.SizeY).Select(i => FakeBuildTable.Get(new(box.X, box.Y + i, box.Z))).ToArray();
        public (ushort[]? Units, string Reason) Sample(CellBox box) => SampleRefusal?.Invoke(box) is { } refused ? (null, refused)
            : ReadBackFails && Calls.Count > 0
            ? (null, "water could not be sampled after the write") : (Enumerable.Range(0, box.SizeY)
                .Select(i => Wet.GetValueOrDefault(new(box.X, box.Y + i, box.Z))).ToArray(), "");
        public string Check(CellBox box, WaterOptions options) => CheckWith?.Invoke(box, options) ?? DenyBox?.Invoke(box) ?? Denial;
        public void Keep(CellBox box) { Keeps++; }
        public Task NextTick() { Waits++; Loaded = true; Waiting?.Invoke(); return NextTickWith?.Invoke() ?? WaitTask ?? (Ticking ? Build.NextServiceTick() : Task.CompletedTask); }
        public (WaterStatus Status, int Units) Add(WorldPosition at, int units, double radius, bool sphere)
        {
            Calls.Add("water add"); Radii.Add(radius); AddedAt.Add(FakeBuildTable.Now());
            if (UnloadedWrites-- > 0) return (RetryStatus, 0);
            if (Blind > 0 && FakeBuildTable.CutAt.TryGetValue(((int)Math.Floor(at.X * 2), (int)Math.Floor(at.Y * 2), (int)Math.Floor(at.Z * 2)), out var cut)
                && FakeBuildTable.Now() - cut < (ulong)Blind) return (WaterStatus.Ok, 0);
            if (TakesNothing?.Invoke() == true) return (WaterStatus.Ok, 0);
            WaterWriting?.Invoke();
            var p = new CellPos((int)Math.Floor(at.X * 2), (int)Math.Floor(at.Y * 2), (int)Math.Floor(at.Z * 2));
            var left = units + ExtraWaterOnAdd - ShortOnAdd; ExtraWaterOnAdd = 0; ShortOnAdd = 0; // another flow joins before the after-sample
            bool Solid(CellPos c) => Solids && !FakeBuildTable.Get(c).IsAir;
            if (Solid(p)) p = p with { Y = p.Y + 1 };
            if (Solid(p)) return (WaterStatus.Ok, 0);
            while (left > 0)
            {
                while (Solid(p)) p = p with { Y = p.Y + 1 };
                var n = Math.Min(256 - Wet.GetValueOrDefault(p), left);
                Wet[p] = (ushort)(Wet.GetValueOrDefault(p) + n); left -= n;
                p = p with { Y = p.Y + 1 };
            }
            return (WaterStatus.Ok, units);
        }
        public (WaterStatus Status, int Units) Remove(WorldPosition at, int units, double radius)
        {
            Calls.Add("water remove"); Radii.Add(radius);
            WaterWriting?.Invoke();
            var p = new CellPos((int)Math.Floor(at.X * 2), (int)Math.Floor(at.Y * 2), (int)Math.Floor(at.Z * 2));
            if (ColumnRemove)
            {
                var left = units;
                foreach (var k in Wet.Keys.Where(k => k.X == p.X && k.Z == p.Z && Wet[k] > 0).OrderByDescending(k => k.Y).ToArray())
                {
                    var m = Math.Min(Wet[k], left);
                    Wet[k] = (ushort)(Wet[k] - m); left -= m;
                    if (left == 0) break;
                }
                AfterRemove?.Invoke();
                return (WaterStatus.Ok, units - left);
            }
            var n = Math.Min(Wet.GetValueOrDefault(p), units);
            Wet[p] = (ushort)(Wet.GetValueOrDefault(p) - n);
            AfterRemove?.Invoke();
            return (WaterStatus.Ok, n);
        }
        public (WaterStatus Status, int Units) ClearBox(WorldPosition min, WorldPosition max)
        {
            Calls.Add("water clear"); Clears.Add((max.X - min.X, max.Z - min.Z));
            var n = 0;
            foreach (var p in Wet.Keys.ToArray())
                if (p.X * .5 >= min.X && p.X * .5 < max.X && p.Y * .5 >= min.Y && p.Y * .5 < max.Y && p.Z * .5 >= min.Z && p.Z * .5 < max.Z)
                { n += Wet[p]; Wet[p] = 0; }
            return (WaterStatus.Ok, n);
        }
    }

    private static KilnHarness Start(out Fake fake)
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness(); kiln.Step(2); FakeBuildTable.Reset();
        fake = new(); Water.Writes = fake; Water.World = fake;
        return kiln;
    }

    [Fact]
    public async Task Fill_subtracts_existing_water_and_solids_and_keeps_the_region()
    {
        using var kiln = Start(out var f);
        f.Wet[new(Box.X, Box.Y, Box.Z)] = 128;
        var r = await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94001) }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1.5, r.CellsAdded);
        Assert.Equal(1, r.Columns); Assert.True(r.JournalId > 0); Assert.Equal(1, f.Keeps);
        kiln.Run(() => Build.Write(Box with { SizeY = 1 }, [Voxel.Of(2)], new() { Journal = false }));
        f.Wet.Clear();
        r = await kiln.Run(() => Water.Fill(Box, new() { Journal = false, Flags = BuildFlags.Transient }));
        Assert.Equal(1, r.CellsAdded); Assert.Equal(1, f.Keeps);
    }

    [Fact]
    public async Task Pour_Draw_and_Column_use_full_cell_units_and_behaviour_is_unknown_without_the_resource()
    {
        using var kiln = Start(out _);
        var options = new WaterOptions { Actor = new(94010) };
        var pour = await kiln.Run(() => Water.Pour(new(32, 52, 32), .5, .25, options));
        Assert.True(pour.Ok, pour.Reason); Assert.Equal(.5, pour.CellsAdded);
        var column = kiln.Run(() => Water.Column(64, 64, 104, 106));
        Assert.True(column.Ok, column.Reason); Assert.Equal(.5, column.Cells);
        var draw = await kiln.Run(() => Water.Draw(new(32, 52, 32), .5, .25, options));
        Assert.True(draw.Ok, draw.Reason); Assert.Equal(.5, draw.CellsRemoved);
        Assert.Equal(0, kiln.Run(() => Water.Column(64, 64, 104, 106)).Cells);
        Assert.Equal(WaterBehaviour.Unknown, kiln.Run(() => Water.BehaviourOf(1)));
        Assert.Null(kiln.Run(() => Items.Fuel.ReadUnitsPerCharge()));
        Assert.Equal(64, Items.Fuel.UnitsPerCharge); // existing convenience conversions retain the stock scale
    }

    [Fact]
    public async Task Refusals_do_not_write_and_load_wait_has_a_defined_timeout()
    {
        using var kiln = Start(out var f);
        f.Denial = "inside a base (pass InBases)";
        var r = await kiln.Run(() => Water.Fill(Box));
        Assert.False(r.Ok); Assert.Contains("base", r.Reason); Assert.Empty(f.Calls);
        f.Denial = ""; f.Loaded = false;
        r = await kiln.Run(() => Water.Fill(Box, new() { LoadTimeout = TimeSpan.Zero }));
        Assert.False(r.Ok); Assert.Contains("timed out", r.Reason); Assert.Empty(f.Calls);
        r = await kiln.Run(() => Water.Fill(Box));
        Assert.True(r.Ok, r.Reason); Assert.True(f.Waits > 0);
    }

    [Fact]
    public async Task Water_joins_transactions_and_undo_redo_preserve_missing_water()
    {
        using var kiln = Start(out var f);
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(94003), Label = "basin" }));
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94003), Transaction = tx }));
        kiln.Run(() => tx.Commit());
        Assert.Single(Build.History("player:94003"));
        f.Wet[new(Box.X, Box.Y + 1, Box.Z)] = 0; // half of the water flowed away
        var undo = await kiln.Run(() => Build.Undo("player:94003"));
        Assert.False(undo!.Complete); Assert.Equal(1, undo.WaterRestored); Assert.Equal(1, undo.WaterMissing);
        Assert.Contains("flowed or drained", undo.Reason);
        var redo = await kiln.Run(() => Build.Redo("player:94003"));
        Assert.True(redo!.Complete, redo.Reason); Assert.Equal(1, redo.WaterRestored);
        Assert.Equal(256, f.Wet[new(Box.X, Box.Y, Box.Z)]);
        Assert.Equal(0, f.Wet[new(Box.X, Box.Y + 1, Box.Z)]);
    }

    [Fact]
    public async Task Clear_records_before_water_and_GameSave_does_not_keep_a_region()
    {
        using var kiln = Start(out var f);
        f.Wet[new(Box.X, Box.Y, Box.Z)] = 192;
        f.Loaded = false; // the native clear supports inactive chunks and does not need voxel tiles
        var r = await kiln.Run(() => Water.Clear(Box, new() { Actor = new(94004), Flags = BuildFlags.GameSave }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(.75, r.CellsRemoved); Assert.Equal(0, f.Keeps);
        var undo = await kiln.Run(() => Build.Undo("player:94004"));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(.75, undo.WaterRestored);
        Assert.Equal(192, f.Wet[new(Box.X, Box.Y, Box.Z)]);
    }

    [Fact]
    public void Real_base_checks_fail_closed_and_apply_the_optional_own_base_predicate()
    {
        using var kiln = Start(out _);
        var world = new BuildWaterWorld();
        FakeBuildTable.WaterBases = [new(new(777), new(32, 52, 32), new(2, 2, 2), false)];
        kiln.Run(() =>
        {
            Assert.Contains("base", world.Check(Box, new()));
            Assert.Equal("", world.Check(Box, new() { Flags = BuildFlags.InBases }));
            Assert.Contains("may not", world.Check(Box, new() { Flags = BuildFlags.InBases, BasePermission = _ => false }));
            Assert.Equal("", world.Check(Box, new() { Flags = BuildFlags.InBases, BasePermission = b => b.Altar.Value == 777 }));
            FakeBuildTable.BaseReadsAvailable = false;
            Assert.Contains("unavailable", world.Check(Box, new()));
            Assert.Contains("unavailable", world.Check(Box, new() { Flags = BuildFlags.InBases, BasePermission = _ => true }));
        });
    }

    [Fact]
    public async Task Fill_checks_the_native_pour_fringe_not_just_the_selected_column()
    {
        using var kiln = Start(out var f);
        f.DenyBox = b => b.Contains(Box.Min with { X = Box.X - 1 }) ? "inside a neighbouring base" : "";
        var r = await kiln.Run(() => Water.Fill(Box));
        Assert.True(!r.Ok, "error Fill did not check the neighbouring column in the pour's footprint");
        Assert.Contains("base", r.Reason); Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task A_chunk_retry_rechecks_rules_before_writing()
    {
        using var kiln = Start(out var f);
        f.UnloadedWrites = 1;
        f.Waiting = () => f.Denial = "a protected zone";
        var r = await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94005) }));
        Assert.False(r.Ok); Assert.Contains("protected zone", r.Reason); Assert.Empty(f.Wet);
        Assert.Empty(Build.History("player:94005"));
    }

    [Fact]
    public async Task Undo_never_removes_more_than_the_operation_added_when_other_water_flows_in()
    {
        using var kiln = Start(out var f);
        f.ExtraWaterOnAdd = 128;
        var pour = await kiln.Run(() => Water.Pour(new(32, 52, 32), .5, .25, new() { Actor = new(94011) }));
        Assert.True(pour.Ok, pour.Reason); Assert.Equal(.5, pour.CellsAdded);
        Assert.Equal(256, f.Wet[Box.Min]);
        var undo = await kiln.Run(() => Build.Undo("player:94011"));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.True(undo.WaterRestored == .5, $"error undo restored {undo.WaterRestored} cells, but this pour added only 0.5");
        Assert.Equal(128, f.Wet[Box.Min]);
    }

    [Fact]
    public async Task A_write_budget_wait_replans_from_the_water_now_there()
    {
        using var kiln = Start(out var f);
        f.UnloadedWrites = 1; f.RetryStatus = WaterStatus.Budget;
        f.Waiting = () => f.Wet[Box.Min] = 128;
        var r = await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94008) }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(1.5, r.CellsAdded);
        f.Waiting = null;
        var undo = await kiln.Run(() => Build.Undo("player:94008"));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(1.5, undo.WaterRestored);
        Assert.Equal(128, f.Wet[Box.Min]);
    }

    [Fact]
    public async Task Water_is_drawn_before_the_voxels_come_out_and_poured_after_they_are_back()
    {
        using var kiln = Start(out var f);
        var box = Box with { SizeY = 1 };
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(94009) }));
        await kiln.Run(() => Water.Fill(box, new() { Actor = new(94009), Transaction = tx }));
        kiln.Run(() => { Build.Write(box, [Voxel.Of(3)], tx.Options); tx.Commit(); });
        f.WaterWriting = () => Assert.Equal(Voxel.Of(3), FakeBuildTable.Get(box.Min));
        var undo = await kiln.Run(() => Build.Undo("player:94009"));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(Voxel.Air, FakeBuildTable.Get(box.Min));
        var redo = await kiln.Run(() => Build.Redo("player:94009"));
        Assert.True(redo!.Complete, redo.Reason); Assert.Equal(Voxel.Of(3), FakeBuildTable.Get(box.Min));
    }

    [Fact]
    public async Task A_failed_after_sample_retains_explicit_missing_volume_instead_of_guessing_an_undo()
    {
        using var kiln = Start(out var f);
        f.ReadBackFails = true;
        var r = await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94006) }));
        Assert.False(r.Ok); Assert.True(r.JournalId > 0);
        f.ReadBackFails = false;
        var undo = await kiln.Run(() => Build.Undo("player:94006"));
        Assert.False(undo!.Complete); Assert.Equal(2, undo.WaterMissing); Assert.Equal(0, undo.WaterRestored);
        Assert.Equal(512, f.Wet.Values.Sum(x => (int)x));
    }

    [Fact]
    public async Task A_captured_mod_unload_blocker_releases_after_the_water_edit_finishes()
    {
        using var kiln = Start(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("water-unload")); kiln.Step(2);
        var due = new TaskCompletionSource(); f.Loaded = false; f.WaitTask = due.Task;
        var pending = kiln.As(mod, () => Water.Fill(Box));
        // ModContext snapshots these delegates when unload starts; unsubscribing does not erase that snapshot.
        var blocker = kiln.As(mod, () => ((Delegate)typeof(ModContext).GetField("UnloadStarting",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(mod.Context)!)
            .GetInvocationList().Cast<Func<string?>>().Single(x => x()?.Contains("water edit") == true));
        kiln.Run(() => due.SetResult());
        kiln.StepUntil(() => pending.IsCompleted, 20);
        Assert.True((await pending).Ok);
        Assert.True(blocker() is null, "error completed water edit still blocks the captured unload callback");
    }

    [Fact]
    public async Task A_failed_job_waits_for_joined_water_patches_before_constructing_rollback()
    {
        using var kiln = Start(out var f);
        var due = new TaskCompletionSource(); f.WaitTask = due.Task;
        BuildJob job = null!;
        Task<WaterResult>? water = null;
        using var handler = kiln.Run(() => Events.On<BuildEditingEvent>(e =>
        {
            if (e.Kind != BuildEditKind.Write || e.Label != "water rollback") return;
            water = Water.Fill(Box with { SizeX = 2 }, new() { Actor = job.Options.Actor, Transaction = job.Options.Transaction });
            e.Cancel();
        }));
        kiln.Run(() =>
        {
            Build.ConfigureJobs(new() { CellsPerTick = 2, MinimumTicksPerSecond = 0 });
            job = Build.StartJob(Box with { SizeY = 1 }, (_, _) => Voxel.Of(3), new() { Actor = new(94012), Label = "water rollback" });
        });
        kiln.Step();
        Assert.NotNull(water); Assert.False(water.IsCompleted);
        kiln.Run(() => due.SetResult());
        await Assert.ThrowsAsync<InvalidOperationException>(() => water);
        kiln.StepUntil(() => job.Completed.IsCompleted, 30);
        Assert.True(job.Completed.Result.RollbackComplete, job.Completed.Result.Reason);
        Assert.True(f.Wet.Values.Sum(x => (int)x) == 0, "error rollback omitted the water appended after its construction");
    }

    [Fact]
    public async Task A_transaction_cannot_commit_while_a_water_edit_is_waiting()
    {
        using var kiln = Start(out var f);
        var due = new TaskCompletionSource();
        f.Loaded = false; f.WaitTask = due.Task;
        var tx = kiln.Run(() => Build.BeginTransaction(new() { Actor = new(94007) }));
        var pending = kiln.Run(() => Water.Fill(Box, new() { Actor = new(94007), Transaction = tx }));
        kiln.Run(() => Assert.Throws<InvalidOperationException>(() => tx.Commit()));
        kiln.Run(() => due.SetResult());
        var result = await pending; Assert.True(result.Ok, result.Reason);
        kiln.Run(() => tx.Commit());
        Assert.Single(Build.History("player:94007"));
    }

    [Fact]
    public async Task Column_budget_slices_fills_and_bad_arguments_never_reach_the_game()
    {
        using var kiln = Start(out var f);
        var r = await kiln.Run(() => Water.Fill(Box with { SizeX = 3 }, new() { ColumnsPerStep = 1, Journal = false }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(3, r.Columns); Assert.Equal(2, f.Waits);
        await Assert.ThrowsAsync<ArgumentException>(() => kiln.Run(() => Water.Pour(new(32, 52, 32), double.NaN)));
        await Assert.ThrowsAsync<ArgumentException>(() => kiln.Run(() => Water.Draw(new(32, 52, 32), 1, double.PositiveInfinity)));
        await Assert.ThrowsAsync<ArgumentException>(() => kiln.Run(() => Water.Fill(Box, new() { ColumnsPerStep = 0 })));
        Assert.NotNull(r.DisplayName); Assert.NotNull(r.Reason); Assert.NotNull(new WaterOptions().DisplayName);
    }

    [Fact]
    public async Task Large_requests_go_through_past_the_old_caps()
    {
        using var kiln = Start(out var f);
        // a radius past the old 8 m cap reaches the game as asked
        var r = await kiln.Run(() => Water.Pour(new(32, 52, 32), 4, 12, new() { Journal = false, ColumnsPerStep = 10_000 }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(12, f.Radii[^1]); Assert.Equal(4, r.CellsAdded);
        r = await kiln.Run(() => Water.Draw(new(32, 52, 32), 4, 20, new() { Journal = false, ColumnsPerStep = 10_000 }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(20, f.Radii[^1]);
        // a column taller than the old 128 cells
        var column = kiln.Run(() => Water.Column(64, 64, 0, 200));
        Assert.True(column.Ok, column.Reason); Assert.Equal(200, column.Units.Count);
        // more than the old 64 columns a step, each 200 cells tall: one step, no yield
        var waits = f.Waits;
        r = await kiln.Run(() => Water.Clear(new CellBox(64, 0, 64, 10, 200, 10), new() { ColumnsPerStep = 100, Journal = false }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(100, r.Columns); Assert.Equal(waits, f.Waits);
        r = await kiln.Run(() => Water.Fill(new CellBox(200, 0, 200, 9, 200, 9), new() { ColumnsPerStep = 81, Journal = false, Flags = BuildFlags.DryRun }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(81, r.Columns); Assert.Equal(waits, f.Waits);
    }
    [Fact]
    public async Task Undo_and_redo_recheck_the_edit_rules_before_writing_water()
    {
        using var kiln = Start(out var f);
        var r = await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94013) }));
        Assert.True(r.Ok, r.Reason);
        f.Denial = "inside a base (pass InBases)"; // a base now covers the poured water
        var calls = f.Calls.Count;
        var undo = await kiln.Run(() => Build.Undo("player:94013"));
        Assert.True(f.Calls.Count == calls, "error undo wrote water without checking the edit's base and zone rules");
        Assert.False(undo!.Complete); Assert.Equal(2, undo.WaterMissing); Assert.Contains("base", undo.Reason);
        Assert.Equal(512, f.Wet.Values.Sum(x => (int)x));
        f.Denial = "";
        r = await kiln.Run(() => Water.Fill(Box with { X = Box.X + 4 }, new() { Actor = new(94017) }));
        Assert.True(r.Ok, r.Reason);
        undo = await kiln.Run(() => Build.Undo("player:94017"));
        Assert.True(undo!.Complete, undo.Reason);
        f.Denial = "a protected zone"; calls = f.Calls.Count;
        var redo = await kiln.Run(() => Build.Redo("player:94017"));
        Assert.True(f.Calls.Count == calls, "error redo wrote water without checking the edit's rules");
        Assert.False(redo!.Complete); Assert.Contains("protected zone", redo.Reason);
    }

    [Fact]
    public async Task History_keeps_only_the_bases_the_edit_was_allowed_not_the_mods_predicate()
    {
        using var kiln = Start(out var f);
        var real = new BuildWaterWorld();
        f.CheckWith = real.Check;
        FakeBuildTable.WaterBases = [new(new(777), new(32, 52, 32), new(2, 2, 2), false)];
        var asked = 0;
        WaterOptions Own(uint actor) => new()
        {
            Actor = new(actor), Flags = BuildFlags.InBases, BasePermission = b => { asked++; return b.Altar.Value == 777; },
        };
        var r = await kiln.Run(() => Water.Fill(Box, Own(94014)));
        Assert.True(r.Ok, r.Reason);
        r = await kiln.Run(() => Water.Fill(Box with { X = Box.X + 1 }, Own(94015)));
        Assert.True(r.Ok, r.Reason);
        var seen = asked;
        var undo = await kiln.Run(() => Build.Undo("player:94014"));
        Assert.True(undo!.Complete, undo.Reason);
        FakeBuildTable.WaterBases = [.. FakeBuildTable.WaterBases, new(new(778), new(32, 52, 32), new(1, 1, 1), false)];
        undo = await kiln.Run(() => Build.Undo("player:94015"));
        Assert.True(!undo!.Complete, "error undo wrote water into a base the edit was never allowed to touch");
        Assert.Contains("may not edit", undo.Reason);
        Assert.True(asked == seen, "error history kept and called the mod's base predicate");
    }

    [Fact]
    public async Task A_retried_undo_after_a_partial_reversal_never_reverses_the_same_volume_twice()
    {
        using var kiln = Start(out var f);
        var r = await kiln.Run(() => Water.Fill(Box, new() { Actor = new(94016) }));
        Assert.True(r.Ok, r.Reason);
        var top = Box.Min with { Y = Box.Y + 1 };
        f.SampleRefusal = b => b.SizeY == 1 && b.Contains(Box.Min) ? "FrameBudget" : null;
        await Assert.ThrowsAsync<BuildException>(() => kiln.Run(() => Build.Undo("player:94016", TimeSpan.Zero)));
        Assert.Equal(0, f.Wet[top]); // the top cell was drawn back before the stall (removals go from the surface down)
        f.SampleRefusal = null;
        f.Wet[top] = 256; // other water flowed into the drained cell since
        var undo = await kiln.Run(() => Build.Undo("player:94016"));
        Assert.True(f.Wet[top] == 256, "error a retried undo drew the already reversed volume a second time");
        Assert.Equal(0, f.Wet[Box.Min]); Assert.True(undo!.Complete, undo.Reason);
    }

    [Fact]
    public async Task Water_undo_keeps_one_redo_patch_per_column_and_skips_unchanged_cells()
    {
        using var kiln = Start(out var f);
        var box = new CellBox(64, 104, 64, 2, 128, 1);
        kiln.Run(() => Build.Write(box with { Y = box.Y + 2, SizeY = 126 }, Enumerable.Repeat(Voxel.Of(2), 252).ToArray(),
            new() { Journal = false }));
        var r = await kiln.Run(() => Water.Fill(box, new() { Actor = new(94018), ColumnsPerStep = 2 }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(4, r.CellsAdded);
        var waits = f.Waits;
        var undo = await kiln.Run(() => Build.Undo("player:94018"));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(4, undo.WaterRestored);
        Assert.True(f.Waits == waits, $"error undo spent {f.Waits - waits} steps walking unchanged water cells");
        // Kiln.Quests has a public Journal too: reach Kiln.Build's internal one by its assembly.
        var redo = (JournalEntry)typeof(Build).Assembly.GetType("Kiln.Journal")!.GetMethod("Last")!.Invoke(null, ["player:94018", true])!;
        Assert.True(redo.Water.Count == 2, $"error undo kept {redo.Water.Count} redo patches, not one per column");
        var redone = await kiln.Run(() => Build.Redo("player:94018"));
        Assert.True(redone!.Complete, redone.Reason); Assert.Equal(1024, f.Wet.Values.Sum(x => (int)x));
    }

    [Fact]
    public async Task A_not_loaded_answer_ends_at_the_timeout_and_names_both_meanings()
    {
        using var kiln = Start(out var f);
        f.UnloadedWrites = int.MaxValue;
        var r = await kiln.Run(() => Water.Fill(Box, new() { LoadTimeout = TimeSpan.Zero, Journal = false }));
        Assert.False(r.Ok); Assert.Contains("timed out", r.Reason); Assert.Empty(f.Wet);
        Assert.True(r.Reason.Contains("isn't running"), $"error the reason does not say the game's water may not be running: {r.Reason}");
    }

    [Fact]
    public async Task Clear_walks_one_column_per_call_and_slices_calls_by_the_column_budget()
    {
        using var kiln = Start(out var f);
        var r = await kiln.Run(() => Water.Clear(Box with { SizeX = 3, SizeZ = 2 }, new() { ColumnsPerStep = 2, Journal = false }));
        Assert.True(r.Ok, r.Reason); Assert.Equal(6, r.Columns); Assert.Equal(2, f.Waits);
        Assert.Equal(6, f.Clears.Count); Assert.All(f.Clears, c => Assert.Equal((.5, .5), c));
    }
    [Fact]
    public void Grouped_water_history_merges_rules_per_actor_and_flags_and_keeps_only_bases_every_edit_allowed()
    {
        var a = new WaterRules(new(1), BuildFlags.InBases, new HashSet<EntityId> { new(7), new(8) });
        var b = new WaterRules(new(1), BuildFlags.InBases, new HashSet<EntityId> { new(8), new(9) });
        var free = new WaterRules(new(1), BuildFlags.InBases, null);
        var zones = new WaterRules(new(1), BuildFlags.RespectZones, null);
        var merged = WaterRules.Merge([a, free], [b, zones]);
        Assert.Equal(2, merged.Length);
        var bases = merged.Single(r => r.Flags == BuildFlags.InBases).Options.BasePermission!;
        Assert.True(bases(new(new(8), default, default, false)));
        Assert.False(bases(new(new(7), default, default, false))); Assert.False(bases(new(new(9), default, default, false)));
        Assert.Null(merged.Single(r => r.Flags == BuildFlags.RespectZones).Options.BasePermission);
    }

    [Fact]
    public async Task Undo_and_redo_reverse_whole_columns_when_the_game_takes_water_from_the_surface()
    {
        // kw-lab: a 4-cell column's undo walked its cells bottom-up, and each Remove lowered the surface instead, so the
        // upper cells read dry before their turn: half of a filled basin stayed. Removals now go top-down.
        using var kiln = Start(out var f);
        f.ColumnRemove = true;
        var box = Box with { SizeY = 4 };
        var options = new WaterOptions { Actor = new(94030) };
        int Units() => Enumerable.Range(0, 4).Sum(i => f.Wet.GetValueOrDefault(new(box.X, box.Y + i, box.Z)));
        var fill = await kiln.Run(() => Water.Fill(box, options));
        Assert.Equal(4, fill.CellsAdded);
        var undo = await kiln.Run(() => Build.Undo("player:94030"));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(4, undo.WaterRestored); Assert.Equal(0, Units());
        var redo = await kiln.Run(() => Build.Redo("player:94030"));
        Assert.True(redo!.Complete, redo.Reason); Assert.Equal(4, redo.WaterRestored); Assert.Equal(1024, Units());
        var clear = await kiln.Run(() => Water.Clear(box, options));
        Assert.Equal(4, clear.CellsRemoved);
        undo = await kiln.Run(() => Build.Undo("player:94030"));
        Assert.True(undo!.Complete, undo.Reason); Assert.Equal(4, undo.WaterRestored); Assert.Equal(1024, Units());
        redo = await kiln.Run(() => Build.Redo("player:94030"));
        Assert.True(redo!.Complete, redo.Reason); Assert.Equal(4, redo.WaterRestored); Assert.Equal(0, Units());
    }

    [Theory]
    [InlineData(1, 10, true)]   // a 4-cell fill: 1024 units recorded, 1% of them 10.24
    [InlineData(1, 11, false)]
    [InlineData(1, 250, false)]
    [InlineData(6, 255, true)]  // the lab's 6x6x4 basin: 36864 units recorded, 1% past a cell, so the allowance is one cell
    [InlineData(6, 256, false)]
    public async Task An_undo_short_by_under_1_percent_of_its_water_and_under_a_cell_is_complete(int side, int shortUnits,
        bool complete)
    {
        // kw-lab: undoing a full basin's Fill always came out 0.98 cells short (Complete=false): the game reported every
        // cell added while the sampled top cell read 248 of 256. The sampling's precision is allowed for, relative to what
        // was recorded: short by less than 1% of it and less than a cell is complete; WaterMissing still says how much.
        using var kiln = Start(out var f);
        var box = Box with { SizeX = side, SizeY = 4, SizeZ = side };
        f.ShortOnAdd = shortUnits;
        var fill = await kiln.Run(() => Water.Fill(box, new() { Actor = new(94032) }));
        Assert.Equal(4 * side * side, fill.CellsAdded);
        var undo = await kiln.Run(() => Build.Undo("player:94032"));
        Assert.Equal(shortUnits / 256.0, undo!.WaterMissing, 6);
        Assert.Equal(complete, undo.Complete);
        if (complete) Assert.Equal("", undo.Reason);
        else Assert.Contains("water", undo.Reason);
        Assert.Equal(0, f.Wet.Values.Sum(v => (int)v));
    }

    [Fact]
    public async Task An_undo_of_a_small_pour_that_flowed_away_is_not_complete()
    {
        // review of kw-lab: a 0.75-cell Pour whose water had flowed away undid with Complete=true, an empty Reason and
        // WaterRestored=0. Nothing of the recorded water came back, so it is incomplete, however little it was.
        using var kiln = Start(out var f);
        var pour = await kiln.Run(() => Water.Pour(new(32.25, 52.25, 32.25), .75, .25, new() { Actor = new(94033) }));
        Assert.True(pour.Ok, pour.Reason);
        Assert.Equal(192, f.Wet.Values.Sum(v => (int)v));
        f.Wet.Clear(); // it flows away
        var undo = await kiln.Run(() => Build.Undo("player:94033"));
        Assert.False(undo!.Complete);
        Assert.Equal(0, undo.WaterRestored);
        Assert.Equal(.75, undo.WaterMissing, 6);
        Assert.Contains("water", undo.Reason);
    }

    [Fact]
    public async Task A_radius_below_half_a_cell_reaches_the_target_column_as_half_a_cell_does()
    {
        // kw-lab: the game's Add and Remove reach no column with a radius under half a cell (0.249 m added and removed
        // nothing and answered OK); 0.25 m reaches the target column.
        using var kiln = Start(out var f);
        var options = new WaterOptions { Actor = new(94031) };
        var pour = await kiln.Run(() => Water.Pour(new(32.25, 52.25, 32.25), 1, .1, options));
        Assert.True(pour.Ok, pour.Reason);
        var draw = await kiln.Run(() => Water.Draw(new(32.25, 52.25, 32.25), 1, .01, options));
        Assert.True(draw.Ok, draw.Reason);
        Assert.Equal([.25, .25], f.Radii);
        pour = await kiln.Run(() => Water.Pour(new(32.25, 52.25, 32.25), 1, .75, options));
        Assert.Equal(.75, f.Radii[^1]);
    }
}
