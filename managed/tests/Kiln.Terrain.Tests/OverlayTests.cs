// SPDX-License-Identifier: MIT
// The overlay engine against the contract (docs/kiln/services/terrain.md): lowering and its refusals, batches and the
// budget, the ledger's rules (re-run, upgrade over an edit, resume, other mods, bases, worlds), and the events.
using Kiln;
using Xunit;

namespace TerrainTests;

public sealed class OverlayTests
{
    private static readonly TerrainPaletteEntry[] Palette = [new(12), new(0), new(40, 128)];

    /// <summary>A solid box of palette number <paramref name="number"/>.</summary>
    private static TerrainPatch Solid(string id, int version, CellBox region, byte number = 1, TerrainPersistence keep = TerrainPersistence.Kept)
    {
        var cells = new byte[region.Count];
        Array.Fill(cells, number);
        return new TerrainPatch(id, version, region, new TerrainVoxelVolume(cells), Palette, keep);
    }

    private sealed class Run(MemoryWorld world, string mod = "mod-a", TerrainSession? session = null)
    {
        public readonly MemoryWorld World = world;
        public readonly TerrainSession Session = session ?? new TerrainSession();
        public readonly List<TerrainChangedEvent> Events = [];

        public TerrainResult Apply(TerrainPatch patch, TerrainApplyOptions? options = null)
        {
            var o = options ?? new TerrainApplyOptions();
            var t = new TerrainEngine(World.For(mod), Session, Events.Add).Apply(TerrainPlan.Lower(patch), o, TerrainPlan.BatchEdge(o.CellsPerTick));
            Assert.True(t.IsCompleted, "the in-memory world never waits");
            return t.GetAwaiter().GetResult();
        }

        public TerrainPlanReport Inspect(TerrainPatch patch, TerrainApplyOptions? options = null)
        {
            var o = options ?? new TerrainApplyOptions();
            return new TerrainEngine(World.For(mod), Session, null).Inspect(TerrainPlan.Lower(patch), o, TerrainPlan.BatchEdge(o.CellsPerTick)).GetAwaiter().GetResult();
        }

        public TerrainEngine Engine => new(World.For(mod), Session, null);
    }

    [Fact]
    public void No_world_refuses_ledger_queries_and_forgetting_without_opening_a_sidecar()
    {
        var world = new MemoryWorld { Running = false, BookError = new InvalidOperationException("no world sidecar") };
        var run = new Run(world);
        Assert.Empty(run.Engine.Applied());
        Assert.False(run.Engine.Forget("hill"));
    }

    [Fact]
    public void A_joined_or_ended_session_refuses_apply_without_waiting_for_a_server_tick()
    {
        var world = new MemoryWorld { Running = false, CanWait = false, OnTick = () => throw new InvalidOperationException("no server ticks") };
        Assert.Equal(TerrainState.Refused, new Run(world).Apply(Solid("hill", 1, new CellBox(64, 96, 64, 8, 8, 8))).State);
        Assert.Equal(0, world.Ticks);
    }

    // ---- lowering ----

    [Fact]
    public void A_patch_that_is_no_patch_throws_before_anything_is_read()
    {
        var box = new CellBox(64, 96, 64, 8, 8, 8);
        var ok = Solid("vein", 1, box);
        TerrainPlan.Lower(ok);
        TerrainPatch[] bad =
        [
            ok with { Id = "" }, ok with { Id = "Vein" }, ok with { Id = new string('a', 65) }, ok with { Version = 0 },
            ok with { Region = new CellBox(64, 96, 64, 0, 8, 8) },
            Solid("vein", 1, new CellBox(0, 0, 0, 257, 1, 1)),
            ok with { Region = new CellBox(64, 96, 64, 8, 8, 9) },                    // 576 cells for 512 numbers
            ok with { Region = new CellBox(-8, 96, 64, 8, 8, 8) },
            ok with { Region = new CellBox(64, 8190, 64, 8, 8, 8) },                  // above y 8191
            ok with { Palette = [] },
            ok with { Palette = [new(117)] }, ok with { Palette = [new(127)] }, ok with { Palette = [new(213)] },
            ok with { Palette = [new(12, 0)] },
            ok with { Source = new TerrainVoxelVolume([.. Enumerable.Repeat((byte)4, 512)]) },   // palette has three
            ok with { Source = new TerrainVoxelVolume(new byte[512]) },               // addresses nothing
            ok with { Source = new TerrainHeightfield([.. Enumerable.Repeat(float.NaN, 64)], 1) },
            ok with { Source = new TerrainHeightfield([.. Enumerable.Repeat(9f, 64)], 1) },       // above SizeY
            ok with { Source = new TerrainHeightfield(new float[63], 1) },
            ok with { Source = new TerrainHeightfield(new float[64], 2) },            // fill is air
            ok with { Source = new TerrainHeightfield(new float[64], 1, Surface: 9) },
            ok with { Persistence = (TerrainPersistence)7 },
        ];
        for (var i = 0; i < bad.Length; i++)
        {
            var e = Record.Exception(() => TerrainPlan.Lower(bad[i]));
            Assert.True(e is ArgumentException, $"case {i} did not throw ArgumentException: {e?.GetType().Name ?? "nothing"}");
        }
        // 2^20 cells is the most: 128 x 64 x 128 passes, 128 x 65 x 128 does not
        TerrainPlan.Lower(Solid("big", 1, new CellBox(0, 0, 0, 128, 64, 128)));
        Assert.Throws<ArgumentException>(() => TerrainPlan.Lower(Solid("big", 1, new CellBox(0, 0, 0, 128, 65, 128))));
        Assert.Throws<ArgumentException>(() => TerrainPlan.BatchEdge(511));
        Assert.Throws<ArgumentException>(() => TerrainPlan.BatchEdge(262145));
    }

    [Fact]
    public void A_region_outside_the_grid_throws_once_the_grid_is_known()
    {
        var run = new Run(new MemoryWorld());
        var e = Record.Exception(() => run.Apply(Solid("edge", 1, new CellBox(20476, 96, 64, 8, 8, 8))));
        Assert.IsType<ArgumentException>(e);
        Assert.Empty(run.World.Writes);
    }

    [Fact]
    public void A_heightfield_lowers_to_columns_with_a_surface_and_a_partly_filled_top()
    {
        var region = new CellBox(64, 100, 64, 2, 4, 1);
        var patch = new TerrainPatch("mound", 1, region, new TerrainHeightfield([2.5f, 0f], Fill: 1, Surface: 3, SurfaceDepth: 1), Palette);
        var plan = TerrainPlan.Lower(patch);
        Voxel At(int x, int y) => plan.Target[region.Index(x, y, 0)];
        Assert.Equal(Voxel.Of(12), At(0, 0));
        Assert.Equal(Voxel.Of(12), At(0, 1));
        Assert.Equal(Voxel.Of(40, 64), At(0, 2));           // half of the surface entry's fill 128, surface material
        Assert.Equal(Voxel.Air, At(0, 3));
        Assert.Equal(Voxel.Air, At(1, 0));                  // height 0: the column is dug out
        Assert.Equal(8, plan.AddressedCells);               // replace addresses every cell

        var add = TerrainPlan.Lower(patch with { Source = new TerrainHeightfield([2.5f, 0f], 1, TerrainHeightMode.AddOnTop) });
        Assert.Equal(3, add.AddressedCells);                // adding never addresses the air above
        Assert.True(add.OnlyAdd);
    }

    [Fact]
    public void Adding_on_top_never_digs()
    {
        var world = new MemoryWorld();
        var region = new CellBox(64, 96, 64, 1, 8, 1);      // ground is solid below y 100
        world.Set(64, 101, 64, Voxel.Of(7));                // a rock a player left above the surface
        var run = new Run(world);
        var r = run.Apply(new TerrainPatch("add", 1, region, new TerrainHeightfield([6f], 1, TerrainHeightMode.AddOnTop), Palette));
        Assert.Equal(TerrainState.Completed, r.State);
        Assert.Equal(1, r.ChangedCells);                    // only y 100 was air below the height
        Assert.Equal(Voxel.Of(1), world.Get(64, 99, 64));   // the ground stayed the ground's material
        Assert.Equal(Voxel.Of(12), world.Get(64, 100, 64));
        Assert.Equal(Voxel.Of(7), world.Get(64, 101, 64));  // solid already: left alone
    }

    [Fact]
    public void The_same_patch_lowers_to_the_same_content_and_json_reads_back_equal()
    {
        var box = new CellBox(64, 96, 64, 8, 8, 8);
        var a = TerrainPlan.Lower(Solid("vein", 1, box));
        var b = TerrainPlan.Lower(Solid("other-name", 5, box));
        Assert.Equal(a.ContentHash, b.ContentHash);         // id and version are not content
        Assert.NotEqual(a.ContentHash, TerrainPlan.Lower(Solid("vein", 1, box, 3)).ContentHash);
        Assert.NotEqual(a.ContentHash, TerrainPlan.Lower(Solid("vein", 1, box.Offset(new CellPos(8, 0, 0)))).ContentHash);

        foreach (var patch in new[]
                 {
                     Solid("vein", 3, box, keep: TerrainPersistence.Transient),
                     new TerrainPatch("mound", 1, new CellBox(64, 100, 64, 2, 4, 1), new TerrainHeightfield([2.5f, 0f], 1, TerrainHeightMode.AddOnTop, 3, 1), Palette),
                 })
        {
            var back = TerrainPatch.FromJson(patch.ToJson());
            var (x, y) = (TerrainPlan.Lower(patch), TerrainPlan.Lower(back));
            Assert.Equal((patch.Id, patch.Version, patch.Region, patch.Persistence), (back.Id, back.Version, back.Region, back.Persistence));
            Assert.Equal(x.ContentHash, y.ContentHash);
            Assert.Equal(x.Target, y.Target);
            Assert.Equal(x.Addressed, y.Addressed);
        }
    }

    [Fact]
    public void Json_that_is_not_a_patch_throws()
    {
        const string good = """{ "id": "v", "version": 1, "region": { "x": 64, "y": 96, "z": 64, "sizeX": 1, "sizeY": 1, "sizeZ": 1 }, "palette": [ { "material": 12 } ], "source": { "kind": "voxelVolume", "cells": "AQ==" } }""";
        Assert.Equal(1, TerrainPlan.Lower(TerrainPatch.FromJson(good)).AddressedCells);
        string[] bad =
        [
            "", "[]", "{", good.Replace("\"version\": 1", "\"version\": \"1\""), good.Replace("\"id\": \"v\", ", ""),
            good.Replace("voxelVolume", "signedDistance"), good.Replace("\"cells\": \"AQ==\"", "\"cells\": \"*\""),
            good.Replace("\"sizeZ\": 1", "\"sizeZ\": 1, \"sizeW\": 1"), good.Replace("\"material\": 12", "\"material\": 300"),
            good.Replace("\"version\": 1,", "\"version\": 1, \"persistance\": \"kept\","),
        ];
        foreach (var text in bad) Assert.Throws<ArgumentException>(() => TerrainPatch.FromJson(text));
    }

    // ---- batches and budget ----

    [Fact]
    public void Batches_run_in_a_fixed_order_one_per_tick_and_never_over_the_budget()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var region = new CellBox(60, 90, 60, 40, 20, 40);   // not on the 8-grid on purpose
        var progress = new List<TerrainProgress>();
        var r = run.Apply(Solid("hill", 1, region), new TerrainApplyOptions { CellsPerTick = 4096, Progress = new Collect(progress) });
        Assert.Equal(TerrainState.Completed, r.State);
        Assert.True(r.Ok);
        var boxes = world.Writes.Select(w => w.Box).ToList();
        Assert.Equal(TerrainPlan.Lower(Solid("hill", 1, region)).Batches(16), boxes);
        Assert.Equal(boxes.OrderBy(b => b.Z).ThenBy(b => b.Y).ThenBy(b => b.X).ToList(), boxes);
        Assert.Equal(region.Count, boxes.Sum(b => b.Count));
        Assert.All(world.Writes, w => Assert.InRange(w.Masked, 1, 4096));
        Assert.All(boxes, b => Assert.True(b.X / 16 == (b.X + b.SizeX - 1) / 16 && b.Y / 16 == (b.Y + b.SizeY - 1) / 16 && b.Z / 16 == (b.Z + b.SizeZ - 1) / 16));
        Assert.Equal(Enumerable.Range(0, boxes.Count).ToList(), world.Writes.Select(w => w.Tick).ToList());   // one write a tick
        Assert.Equal(r.Batches, boxes.Count);
        Assert.Equal(region.Count, r.ChangedCells);
        Assert.Equal(boxes.Count, progress.Count);
        Assert.Equal(new TerrainProgress(boxes.Count, boxes.Count, region.Count), progress[^1]);
        // the same patch on a fresh world: the same writes
        var again = new MemoryWorld();
        new Run(again).Apply(Solid("hill", 1, region), new TerrainApplyOptions { CellsPerTick = 4096 });
        Assert.Equal(boxes, again.Writes.Select(w => w.Box).ToList());
    }

    private sealed class Collect(List<TerrainProgress> into) : IProgress<TerrainProgress>
    {
        public void Report(TerrainProgress value) => into.Add(value);
    }

    [Fact]
    public void A_cancel_after_n_batches_reports_n_and_a_second_call_finishes_the_rest()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("hill", 1, new CellBox(64, 96, 64, 32, 8, 8));   // four batches of 8 x 8 x 8 at 512 a tick
        using var cancel = new CancellationTokenSource();
        world.OnTick = () => { if (world.Ticks == 2) cancel.Cancel(); };
        var r = run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512, Cancel = cancel.Token });
        Assert.Equal((TerrainState.Partial, false, 2, "canceled"), (r.State, r.Ok, r.Batches, r.Reason));
        Assert.Equal(2 * 512, r.ChangedCells);
        Assert.Equal(2, run.Events.Count);
        Assert.False(Assert.Single(run.Engine.Applied()).Complete);

        world.OnTick = null;
        var rest = run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal((TerrainState.Completed, 2), (rest.State, rest.Batches));   // the two done batches were not written again
        Assert.Equal(2 * 512, rest.ChangedCells);
        Assert.True(Assert.Single(run.Engine.Applied()).Complete);
    }

    [Fact]
    public void Tiles_that_do_not_load_and_a_refused_write_stop_the_patch_as_partial()
    {
        var world = new MemoryWorld { Loaded = false };
        var run = new Run(world);
        var patch = Solid("hill", 1, new CellBox(64, 96, 64, 16, 8, 8));
        var r = run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal((TerrainState.Partial, 0), (r.State, r.Batches));
        Assert.Contains("did not load", r.Reason);
        Assert.Empty(world.Writes);

        world.Loaded = true;
        world.RefuseWrite = b => b.X == 72 ? BuildRefusal.Canceled : BuildRefusal.None;
        r = run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal((TerrainState.Partial, 1), (r.State, r.Batches));
        Assert.Contains("refused", r.Reason);
        Assert.Single(run.Events);
    }

    // ---- the ledger ----

    [Fact]
    public void A_second_apply_of_the_same_version_reads_and_writes_nothing()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("vein", 1, new CellBox(64, 96, 64, 8, 8, 8));
        Assert.Equal(TerrainState.Completed, run.Apply(patch).State);
        var writes = world.Writes.Count;
        world.Loaded = false;                               // a read would now fail: the no-op must not need one
        var again = run.Apply(patch);
        Assert.Equal((TerrainState.AlreadyApplied, true, 0L, 0), (again.State, again.Ok, again.ChangedCells, again.Batches));
        Assert.Equal(writes, world.Writes.Count);
        Assert.Single(run.Events);
    }

    [Fact]
    public void Other_content_under_the_same_version_and_a_downgrade_are_refused()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var box = new CellBox(64, 96, 64, 8, 8, 8);
        run.Apply(Solid("vein", 2, box));
        var writes = world.Writes.Count;
        var other = run.Apply(Solid("vein", 2, box, 3));
        Assert.Equal((TerrainState.Refused, false), (other.State, other.Ok));
        Assert.Contains("without a new version", other.Reason);
        var down = run.Apply(Solid("vein", 1, box));
        Assert.Equal(TerrainState.Refused, down.State);
        Assert.Contains("downgrade", down.Reason);
        Assert.Equal(writes, world.Writes.Count);
        Assert.Equal(2, Assert.Single(run.Engine.Applied()).Version);
    }

    [Fact]
    public void An_upgrade_writes_only_the_blocks_nobody_changed()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var box = new CellBox(64, 96, 64, 16, 8, 8);        // two blocks
        run.Apply(Solid("vein", 1, box));
        world.Set(66, 98, 66, Voxel.Air);                   // a player digs one cell of the first block
        run.Events.Clear();

        var seen = run.Inspect(Solid("vein", 2, box, 3));
        Assert.Equal((true, TerrainState.Conflict), (seen.Ok, seen.Would));
        Assert.Equal(new TerrainConflict(TerrainConflictKind.PlayerEdit, new CellBox(64, 96, 64, 8, 8, 8)), Assert.Single(seen.Conflicts));
        Assert.Equal(Voxel.Of(12), world.Get(73, 98, 66));  // inspect wrote nothing

        var up = run.Apply(Solid("vein", 2, box, 3));
        Assert.Equal((TerrainState.Conflict, false), (up.State, up.Ok));
        Assert.Equal(new TerrainConflict(TerrainConflictKind.PlayerEdit, new CellBox(64, 96, 64, 8, 8, 8)), Assert.Single(up.Conflicts));
        Assert.Equal(512, up.ChangedCells);
        Assert.Equal(Voxel.Air, world.Get(66, 98, 66));     // the player's cell
        Assert.Equal(Voxel.Of(12), world.Get(65, 98, 66));  // and the rest of that block: version 1, untouched
        Assert.Equal(Voxel.Of(40, 128), world.Get(73, 98, 66));
        Assert.Single(run.Events);

        // the plan gave the block up: asking again says so and writes nothing; version 3 leaves it alone too
        var writes = world.Writes.Count;
        var again = run.Apply(Solid("vein", 2, box, 3));
        Assert.Equal((TerrainState.Conflict, 0), (again.State, again.Batches));
        Assert.Single(again.Conflicts);
        Assert.Equal(writes, world.Writes.Count);
        var info = Assert.Single(run.Engine.Applied());
        Assert.Equal((2, 1, 1), (info.Version, info.Blocks, info.GivenUp));
        var three = run.Apply(Solid("vein", 3, box, 1));
        Assert.Equal(TerrainState.Conflict, three.State);
        Assert.Equal(Voxel.Of(12), world.Get(65, 98, 66));
        Assert.Equal(Voxel.Of(12), world.Get(73, 98, 66));  // the clean block followed to version 3
    }

    [Fact]
    public void An_upgrade_that_grows_writes_the_new_blocks_and_one_that_shrinks_lets_go_of_the_old()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        run.Apply(Solid("vein", 1, new CellBox(64, 96, 64, 8, 8, 8)));
        var grown = run.Apply(Solid("vein", 2, new CellBox(64, 96, 64, 16, 8, 8), 3));
        Assert.Equal((TerrainState.Completed, 1024L), (grown.State, grown.ChangedCells));
        Assert.Equal(2, Assert.Single(run.Engine.Applied()).Blocks);
        var shrunk = run.Apply(Solid("vein", 3, new CellBox(72, 96, 64, 8, 8, 8), 1));
        Assert.Equal(TerrainState.Completed, shrunk.State);
        Assert.Equal(1, Assert.Single(run.Engine.Applied()).Blocks);
        // the block version 3 no longer addresses is free: another mod may take it
        var other = new Run(world, "mod-b", run.Session);
        Assert.Equal(TerrainState.Completed, other.Apply(Solid("b", 1, new CellBox(64, 96, 64, 8, 8, 8))).State);
    }

    [Fact]
    public void An_interrupted_apply_resumes_by_the_fingerprints()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("hill", 1, new CellBox(64, 96, 64, 24, 8, 8));   // three blocks, one a tick
        using var cancel = new CancellationTokenSource();
        world.OnTick = () => { if (world.Ticks == 2) cancel.Cancel(); };
        run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512, Cancel = cancel.Token });
        world.OnTick = null;
        world.Set(64, 97, 64, Voxel.Of(5));                 // someone changes a block that was written already
        var writes = world.Writes.Count;
        var r = run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal(TerrainState.Conflict, r.State);
        Assert.Equal(new CellBox(64, 96, 64, 8, 8, 8), Assert.Single(r.Conflicts).Block);
        Assert.Equal(Voxel.Of(5), world.Get(64, 97, 64));
        Assert.Equal(writes + 1, world.Writes.Count);       // only the third block was still to write
        Assert.Equal(new CellBox(80, 96, 64, 8, 8, 8), world.Writes[^1].Box);
    }

    [Fact]
    public void Another_mods_plan_on_the_same_block_is_refused_by_name_and_nothing_is_written()
    {
        var world = new MemoryWorld();
        var a = new Run(world);
        a.Apply(Solid("vein", 1, new CellBox(64, 96, 64, 8, 8, 8)));
        var b = new Run(world, "mod-b", a.Session);
        var writes = world.Writes.Count;
        var r = b.Apply(Solid("mound", 1, new CellBox(70, 98, 70, 8, 8, 8), 3));   // touches a's block and seven others
        Assert.Equal((TerrainState.Refused, false), (r.State, r.Ok));
        Assert.Equal(new TerrainConflict(TerrainConflictKind.OtherPlan, new CellBox(64, 96, 64, 8, 8, 8), "mod-a/vein"), Assert.Single(r.Conflicts));
        Assert.Equal(writes, world.Writes.Count);
        Assert.Empty(b.Events);
        Assert.Empty(b.Engine.Applied());
        var seen = b.Inspect(Solid("mound", 1, new CellBox(70, 98, 70, 8, 8, 8), 3));
        Assert.Equal(TerrainState.Refused, seen.Would);
        Assert.Equal("mod-a/vein", Assert.Single(seen.Conflicts).Owner);

        // once a forgets the plan the block is nobody's; the cells a wrote stay
        Assert.True(a.Engine.Forget("vein"));
        Assert.False(a.Engine.Forget("vein"));
        Assert.Equal(Voxel.Of(12), world.Get(64, 96, 64));
        Assert.Equal(TerrainState.Completed, b.Apply(Solid("mound", 1, new CellBox(70, 98, 70, 8, 8, 8), 3)).State);
    }

    [Fact]
    public void A_plan_that_is_still_being_applied_holds_its_blocks_against_another_mod()
    {
        var world = new MemoryWorld();
        var a = new Run(world);
        var b = new Run(world, "mod-b", a.Session);
        TerrainResult? fromB = null;
        // at a's first tick boundary, b tries the block a has not reached yet
        world.OnTick = () =>
        {
            if (fromB is not null) return;
            world.OnTick = null;
            fromB = b.Apply(Solid("late", 1, new CellBox(72, 96, 64, 8, 8, 8), 3));
        };
        var r = a.Apply(Solid("hill", 1, new CellBox(64, 96, 64, 16, 8, 8)), new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal(TerrainState.Completed, r.State);
        Assert.Equal(TerrainState.Refused, fromB!.State);
        Assert.Equal("mod-a/hill", Assert.Single(fromB.Conflicts).Owner);
        Assert.Equal(Voxel.Of(12), world.Get(72, 96, 64));
    }

    [Fact]
    public void A_block_in_a_base_is_left_alone_unless_bases_are_allowed()
    {
        var world = new MemoryWorld();
        world.Bases.Add(new CellBox(66, 90, 60, 4, 20, 20));    // inside the first of two blocks
        var run = new Run(world);
        var box = new CellBox(64, 96, 64, 16, 8, 8);
        var seen = run.Inspect(Solid("vein", 1, box));
        Assert.Equal(TerrainState.Conflict, seen.Would);
        Assert.Equal(new TerrainConflict(TerrainConflictKind.BaseZone, new CellBox(64, 96, 64, 8, 8, 8)), Assert.Single(seen.Conflicts));
        Assert.All(world.Writes, w => Assert.True(w.DryRun));
        Assert.Equal(Voxel.Of(1), world.Get(73, 98, 66));

        var r = run.Apply(Solid("vein", 1, box));
        Assert.Equal(TerrainState.Conflict, r.State);
        Assert.Equal(new TerrainConflict(TerrainConflictKind.BaseZone, new CellBox(64, 96, 64, 8, 8, 8)), Assert.Single(r.Conflicts));
        Assert.Equal(512, r.ChangedCells);
        Assert.Equal(Voxel.Of(1), world.Get(65, 98, 66));       // the base's block: the ground as it was
        Assert.Equal(Voxel.Of(12), world.Get(73, 98, 66));
        var again = run.Apply(Solid("vein", 1, box));
        Assert.Equal(TerrainConflictKind.BaseZone, Assert.Single(again.Conflicts).Kind);

        var free = new Run(new MemoryWorld { Bases = { new CellBox(66, 90, 60, 4, 20, 20) } });
        var all = free.Apply(Solid("vein", 1, box), new TerrainApplyOptions { InBases = true });
        Assert.Equal((TerrainState.Completed, 1024L), (all.State, all.ChangedCells));
    }

    [Fact]
    public void A_ledger_belongs_to_its_world()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("vein", 1, new CellBox(64, 96, 64, 8, 8, 8));
        run.Apply(patch);
        world.WorldId = "world-b";
        world.Edits.Clear();                                // another world: untouched ground
        Assert.Empty(run.Engine.Applied());
        var r = run.Apply(patch);
        Assert.Equal((TerrainState.Completed, 512L), (r.State, r.ChangedCells));
        // and world b's plans do not hold blocks in world a
        world.WorldId = "world-a";
        Assert.Single(run.Engine.Applied());
    }

    [Fact]
    public void A_transient_patch_is_not_recorded_and_may_run_again()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("pit", 1, new CellBox(64, 96, 64, 8, 8, 8), 2, TerrainPersistence.Transient);
        Assert.Equal(TerrainState.Completed, run.Apply(patch).State);
        Assert.All(world.Writes, w => Assert.True(w.Transient));
        Assert.Empty(run.Engine.Applied());
        world.Edits.Clear();                                // the restart brought the ground back
        var again = run.Apply(patch);
        Assert.Equal((TerrainState.Completed, 4 * 64L), (again.State, again.ChangedCells));   // y 96..99 were ground
    }

    [Fact]
    public void The_plan_limit_per_mod_and_world_is_64()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        for (var i = 0; i < 64; i++)
            Assert.Equal(TerrainState.Completed, run.Apply(Solid($"p{i}", 1, new CellBox(64 + i * 8, 96, 64, 8, 8, 8))).State);
        var r = run.Apply(Solid("one-more", 1, new CellBox(64, 96, 128, 8, 8, 8)));
        Assert.Equal(TerrainState.Refused, r.State);
        Assert.Contains("64", r.Reason);
        Assert.Equal(TerrainState.AlreadyApplied, run.Apply(Solid("p3", 1, new CellBox(64 + 24, 96, 64, 8, 8, 8))).State);
    }

    [Fact]
    public void A_resume_never_rewrites_a_committed_block_restored_to_its_before_value()
    {
        var world = new MemoryWorld();
        var patch = Solid("resume", 1, new CellBox(64, 104, 64, 16, 8, 8));
        using var cancel = new CancellationTokenSource();
        world.OnTick = cancel.Cancel;
        new Run(world).Apply(patch, new TerrainApplyOptions { CellsPerTick = 512, Cancel = cancel.Token });
        // Save/restart loses session state, then a player removes the first block back to the original air.
        world.Books["world-a|mod-a"] = System.Text.Json.JsonSerializer.Deserialize<TerrainBook>(
            System.Text.Json.JsonSerializer.Serialize(world.Books["world-a|mod-a"]))!;
        world.OnTick = null;
        world.Edits.Clear();
        var result = new Run(world).Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal(TerrainState.Conflict, result.State);
        Assert.Equal(Voxel.Air, world.Get(64, 104, 64));
        Assert.Equal(512, result.ChangedCells);
    }

    [Fact]
    public void A_write_is_recorded_before_readback_can_fail_and_never_adopts_a_foreign_edit()
    {
        foreach (var failReadback in new[] { false, true })
        {
            var world = new MemoryWorld();
            var patch = Solid("receipt", 1, new CellBox(64, 104, 64, 8, 8, 8));
            world.AfterWrite = () =>
            {
                world.Set(64, 104, 64, Voxel.Of(7)); // e.g. a BuildEditEvent handler
                if (failReadback) world.Loaded = false;
            };
            new Run(world).Apply(patch);
            world.AfterWrite = null;
            world.Loaded = true;
            var run = new Run(world);
            var result = run.Apply(patch with { Version = 2 });
            Assert.Equal(TerrainState.Conflict, result.State);
            Assert.Equal(Voxel.Of(7), world.Get(64, 104, 64));
            Assert.Empty(run.Events);
        }
    }

    [Fact]
    public void A_base_fallback_keeps_receipts_when_a_later_block_is_refused()
    {
        var world = new MemoryWorld();
        world.Bases.Add(new CellBox(64, 104, 64, 8, 8, 8));
        world.RefuseWrite = box => box.X == 80 ? BuildRefusal.Canceled : BuildRefusal.None;
        var patch = Solid("fallback", 1, new CellBox(64, 104, 64, 24, 8, 8));
        Assert.Equal(TerrainState.Partial, new Run(world).Apply(patch).State);
        world.Set(72, 104, 64, Voxel.Of(7));
        world.RefuseWrite = null;
        var result = new Run(world).Apply(patch);
        Assert.Equal(TerrainState.Conflict, result.State);
        Assert.Equal(Voxel.Of(7), world.Get(72, 104, 64));
    }

    [Fact]
    public void Malformed_ledgers_are_refused_without_writes_or_exceptions()
    {
        Action<TerrainBook>[] corrupt =
        [
            b => b.Plans = null!,
            b => b.Plans["vein"] = null!,
            b => b.Plans["vein"].Region = null!,
            b => b.Plans["vein"].Blocks = null!,
            b => b.Plans["vein"].Blocks["bad-key"] = new TerrainBlock { GivenUp = true },
            b => b.Plans["vein"].Version = -1,
            b => b.Plans["vein"].Content = "forged",
            b => b.Plans["vein"].Blocks.Values.First().After = "",
            b => b.Plans = Enumerable.Range(0, 65).ToDictionary(i => $"p{i}", _ => b.Plans["vein"]),
        ];
        foreach (var damage in corrupt)
        {
            var world = new MemoryWorld();
            var run = new Run(world);
            var patch = Solid("vein", 1, new CellBox(64, 104, 64, 8, 8, 8));
            run.Apply(patch);
            damage(world.Books["world-a|mod-a"]);
            world.Writes.Clear();
            Assert.Equal(TerrainState.Refused, run.Apply(patch with { Version = 2 }).State);
            Assert.False(run.Inspect(patch).Ok);
            Assert.Empty(run.Engine.Applied());
            Assert.False(run.Engine.Forget("vein"));
            Assert.Empty(world.Writes);
        }
        var unreadable = new Run(new MemoryWorld { BookError = new InvalidDataException("invalid stored JSON") });
        Assert.Equal(TerrainState.Refused, unreadable.Apply(Solid("vein", 1, new CellBox(64, 104, 64, 8, 8, 8))).State);
    }

    [Fact]
    public void Reading_or_inspecting_a_running_plan_does_not_release_its_claims()
    {
        foreach (var transient in new[] { false, true })
        {
            var world = new MemoryWorld();
            var a = new Run(world);
            var b = new Run(world, "mod-b", a.Session);
            var patch = Solid("hill", 1, new CellBox(64, 104, 64, 16, 8, 8));
            world.OnTick = () =>
            {
                world.OnTick = null;
                Assert.Single(a.Engine.Applied());
                a.Inspect(patch);
                Assert.False(a.Engine.Forget("hill"));
                var other = Solid("other", 1, new CellBox(72, 104, 64, 8, 8, 8), 3,
                    transient ? TerrainPersistence.Transient : TerrainPersistence.Kept);
                Assert.Equal(TerrainState.Refused, b.Apply(other).State);
            };
            Assert.Equal(TerrainState.Completed, a.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 }).State);
        }
    }

    [Fact]
    public void An_apply_stops_if_the_world_ends_or_changes_while_it_waits()
    {
        foreach (var duringLoad in new[] { false, true })
        {
            var world = new MemoryWorld();
            var run = new Run(world);
            var patch = Solid("hill", 1, new CellBox(64, 104, 64, 16, 8, 8));
            void Switch() { world.WorldId = "world-b"; }
            if (duringLoad) world.OnLoad = Switch;
            else world.OnTick = Switch;
            var result = run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
            Assert.Equal(TerrainState.Partial, result.State);
            Assert.Equal(duringLoad ? 0 : 1, world.Writes.Count);
            Assert.False(world.Books.ContainsKey("world-b|mod-a"));
        }
        var stopped = new MemoryWorld();
        stopped.OnTick = () => stopped.Running = false;
        var result2 = new Run(stopped).Apply(Solid("stop", 1, new CellBox(64, 104, 64, 16, 8, 8)), new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal(TerrainState.Partial, result2.State);
        Assert.Single(stopped.Writes);
    }

    [Fact]
    public void Inspect_reports_a_refused_probe_as_a_failure()
    {
        var world = new MemoryWorld { RefuseWrite = _ => BuildRefusal.Canceled };
        var run = new Run(world);
        var seen = run.Inspect(Solid("inspect", 1, new CellBox(64, 104, 64, 8, 8, 8)));
        Assert.False(seen.Ok);
        Assert.Equal(TerrainState.Partial, seen.Would);
        Assert.NotNull(seen.Reason);
    }

    [Fact]
    public void An_older_sidecar_cannot_authorize_writes_in_a_newer_world_save()
    {
        var world = new MemoryWorld();
        var patch = Solid("lost-save", 1, new CellBox(64, 104, 64, 16, 8, 8));
        using var cancel = new CancellationTokenSource();
        world.OnTick = cancel.Cancel;
        new Run(world).Apply(patch, new TerrainApplyOptions { CellsPerTick = 512, Cancel = cancel.Token });
        world.OnTick = null;
        world.Match = DataMatch.Older;
        world.Writes.Clear();
        var run = new Run(world);
        Assert.Equal(TerrainState.Refused, run.Apply(patch).State);
        Assert.False(run.Inspect(patch).Ok);
        Assert.False(run.Engine.Forget("lost-save"));
        Assert.Empty(run.Engine.Applied());
        Assert.Empty(world.Writes);
    }

    [Fact]
    public void Repeated_interrupted_region_changes_keep_the_ledger_bounded_and_readable()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        run.Apply(Solid("moving", 1, new CellBox(64, 104, 64, 8, 8, 8)));
        using var cancel = new CancellationTokenSource();
        world.OnTick = cancel.Cancel;
        run.Apply(Solid("moving", 2, new CellBox(72, 104, 64, 16, 8, 8)), new TerrainApplyOptions { CellsPerTick = 512, Cancel = cancel.Token });
        world.OnTick = null;
        Assert.True(run.Apply(Solid("moving", 3, new CellBox(80, 104, 64, 16, 8, 8))).Ok);
        Assert.Single(new Run(world).Engine.Applied());
    }

    [Fact]
    public void Build_exceptions_are_partial_results_in_apply_and_inspect()
    {
        var run = new Run(new MemoryWorld { RefuseWrite = _ => throw new BuildException("world ended") });
        var patch = Solid("exception", 1, new CellBox(64, 104, 64, 8, 8, 8));
        Assert.Equal(TerrainState.Partial, run.Apply(patch).State);
        Assert.False(run.Inspect(patch with { Id = "other" }).Ok);
    }

    [Fact]
    public void Missing_ledger_fields_are_not_defaulted_into_fresh_ownership()
    {
        var world = new MemoryWorld();
        new Run(world).Apply(Solid("vein", 1, new CellBox(64, 104, 64, 8, 8, 8)));
        var json = System.Text.Json.JsonSerializer.Serialize(world.Books["world-a|mod-a"]);
        foreach (var field in new[] { "Plans", "Version", "Region", "Content", "Complete", "Blocks", "EarlierBlocks", "EarlierRegion", "Before", "After", "GivenUp", "Why" })
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(json)!;
            var record = root["Plans"]!["vein"]!;
            var block = record["Blocks"]!["64,104,64"]!;
            var target = field == "Plans" ? root : field is "Before" or "After" or "GivenUp" or "Why" ? block : record;
            target.AsObject().Remove(field);
            Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<TerrainBook>(root.ToJsonString()));
        }
    }

    // ---- the guarded write: an edit made while the batch is being written ----

    [Fact]
    public void An_edit_made_inside_the_write_is_never_written_over_and_its_block_is_given_up()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var region = new CellBox(64, 104, 64, 16, 8, 8);    // two blocks of air, one batch at the default budget
        var patch = Solid("guard", 1, region);
        var foreign = (X: 66, Y: 106, Z: 66);               // a cell of the first block
        var edited = false;
        // another mod's BuildEditingEvent handler: after the overlay read the batch, before kiln.build commits it
        world.Editing = _ =>
        {
            if (edited) return;
            edited = true;
            world.Set(foreign.X, foreign.Y, foreign.Z, Voxel.Of(7));
        };
        var r = run.Apply(patch);

        var first = new CellBox(64, 104, 64, 8, 8, 8);
        Assert.Equal((TerrainState.Conflict, false, 512L, 1), (r.State, r.Ok, r.ChangedCells, r.Batches));
        Assert.Equal(new TerrainConflict(TerrainConflictKind.PlayerEdit, first), Assert.Single(r.Conflicts));
        for (var z = 64; z < 72; z++)
        for (var y = 104; y < 112; y++)
        for (var x = 64; x < 80; x++)
        {
            var want = x >= 72 ? Voxel.Of(12) : (x, y, z) == foreign ? Voxel.Of(7) : Voxel.Air;
            Assert.True(world.Get(x, y, z) == want, $"cell {x},{y},{z} is {world.Get(x, y, z)}, not {want}");
        }
        Assert.Equal(2, world.Stale);                       // the batch, then the block on its own
        var e = Assert.Single(run.Events);                  // one event, for what was written
        Assert.Equal((region, 512L, true), (e.Box, e.CellsChanged, e.Last));
        // the ledger gave the block up: the plan owns one block, and neither a rerun nor version 2 touches the other
        var block = world.Books["world-a|mod-a"].Plans["guard"].Blocks["64,104,64"];
        Assert.Equal((true, (int)TerrainConflictKind.PlayerEdit), (block.GivenUp, block.Why));
        Assert.Equal((true, 1, 1), (run.Engine.Applied()[0].Complete, run.Engine.Applied()[0].Blocks, run.Engine.Applied()[0].GivenUp));
        var writes = world.Writes.Count;
        Assert.Equal((TerrainState.Conflict, 0), (run.Apply(patch).State, world.Writes.Count - writes));
        var two = run.Apply(Solid("guard", 2, region, 3));
        Assert.Equal(TerrainState.Conflict, two.State);
        Assert.Equal(Voxel.Of(7), world.Get(foreign.X, foreign.Y, foreign.Z));
        Assert.Equal(Voxel.Air, world.Get(65, 105, 65));
        Assert.Equal(Voxel.Of(40, 128), world.Get(73, 105, 65));

        // a transient patch leaves the block alone the same way, with nothing to record
        var other = new MemoryWorld();
        var once = false;
        other.Editing = _ => { if (!once) { once = true; other.Set(foreign.X, foreign.Y, foreign.Z, Voxel.Of(7)); } };
        var t = new Run(other).Apply(Solid("pit", 1, region, keep: TerrainPersistence.Transient));
        Assert.Equal((TerrainState.Conflict, 512L), (t.State, t.ChangedCells));
        Assert.Equal((Voxel.Of(7), Voxel.Air, Voxel.Of(12)), (other.Get(foreign.X, foreign.Y, foreign.Z), other.Get(65, 105, 65), other.Get(73, 105, 65)));
        Assert.Empty(other.Books.Values.SelectMany(b => b.Plans.Keys));
    }

    [Fact]
    public void An_editing_handler_that_changes_no_cell_the_batch_writes_does_not_stop_it()
    {
        // nothing changed in between: one write a batch, as before the guard
        var world = new MemoryWorld();
        var calls = 0;
        world.Editing = _ => calls++;
        var r = new Run(world).Apply(Solid("hill", 1, new CellBox(64, 104, 64, 24, 8, 8)), new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal((TerrainState.Completed, 3, 3, 3, 0), (r.State, r.Batches, world.Writes.Count, calls, world.Stale));

        // added on top: the ground's cells are addressed but not written (already full); a handler digs one of them out.
        // The guard compares only what the batch writes, so the batch goes on and the dug cell stays dug; the receipt was
        // the intended "after", so version 2 finds the block changed and leaves it alone.
        var add = new MemoryWorld();
        var region = new CellBox(64, 96, 64, 16, 8, 8);     // ground below y 100, air from it
        TerrainPatch Mound(int version, float height, byte material) =>
            new("mound", version, region, new TerrainHeightfield([.. Enumerable.Repeat(height, 16 * 8)], 1, TerrainHeightMode.AddOnTop), [new(material)]);
        var dug = false;
        add.Editing = _ => { if (!dug) { dug = true; add.Set(66, 97, 66, Voxel.Air); } };
        var run = new Run(add);
        var first = run.Apply(Mound(1, 6, 12));             // y 96 to 101: the ground's four cells full already, two added
        Assert.Equal((TerrainState.Completed, 0), (first.State, add.Stale));
        Assert.Equal((Voxel.Air, Voxel.Of(12)), (add.Get(66, 97, 66), add.Get(66, 101, 66)));
        add.Editing = null;
        var up = run.Apply(Mound(2, 7, 20));                // one cell higher
        Assert.Equal(new TerrainConflict(TerrainConflictKind.PlayerEdit, new CellBox(64, 96, 64, 8, 8, 8)), Assert.Single(up.Conflicts));
        Assert.Equal((Voxel.Air, Voxel.Air, Voxel.Of(20)), (add.Get(66, 97, 66), add.Get(66, 102, 66), add.Get(73, 102, 66)));
    }

    // ---- events ----

    [Fact]
    public void One_event_per_written_batch_and_none_for_a_refusal()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("hill", 4, new CellBox(64, 96, 64, 24, 8, 8));
        run.Apply(patch, new TerrainApplyOptions { CellsPerTick = 512 });
        Assert.Equal(3, run.Events.Count);
        for (var i = 0; i < 3; i++)
        {
            var e = run.Events[i];
            Assert.Equal(("mod-a", "hill", 4, i + 1, 3, i == 2), (e.Mod, e.Plan, e.Version, e.Batch, e.BatchCount, e.Last));
            Assert.Equal(new CellBox(64 + 8 * i, 96, 64, 8, 8, 8), e.Box);
            Assert.Equal(512, e.CellsChanged);
        }
        run.Apply(patch);                                   // already applied
        run.Apply(patch with { Version = 3 });              // refused
        Assert.Equal(3, run.Events.Count);
    }

    [Fact]
    public void Inspect_reports_size_and_writes_nothing()
    {
        var world = new MemoryWorld();
        var run = new Run(world);
        var patch = Solid("hill", 1, new CellBox(60, 96, 64, 12, 8, 8));   // 60..71: two blocks, 4 + 8 wide
        var r = run.Inspect(patch, new TerrainApplyOptions { CellsPerTick = 512, InBases = true });
        Assert.Equal((true, null, TerrainState.Completed), (r.Ok, r.Reason, r.Would));
        Assert.Equal((patch.Region, 768L, 2, 2, 2048L), (r.Box, r.Cells, r.Blocks, r.Batches, r.EstimatedBytes));
        Assert.Empty(world.Writes);
        Assert.Empty(world.Edits);
        Assert.Empty(run.Engine.Applied());

        world.Running = false;
        var off = run.Inspect(patch);
        Assert.Equal((false, TerrainState.Refused), (off.Ok, off.Would));
        world.Running = true;
        world.Loaded = false;
        Assert.False(run.Inspect(patch).Ok);
    }
}

/// <summary>The public face on the test kit's fake world (KilnHarness.Terrain): rows, the error rule, the calls end to end.</summary>
public sealed class FacadeTests
{
    private static readonly CellBox Box = new(64, 96, 64, 16, 8, 8);

    private static TerrainPatch Vein(int version = 1, byte material = 12)
    {
        var cells = new byte[Box.Count];
        Array.Fill(cells, (byte)1);
        return new TerrainPatch("vein", version, Box, new TerrainVoxelVolume(cells), [new TerrainPaletteEntry(material)]);
    }

    private static T Wait<T>(Kiln.TestKit.KilnHarness kiln, Func<Task<T>> call)
    {
        var task = kiln.Run(call);
        kiln.StepUntil(() => task.IsCompleted, 200);
        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void An_overlay_runs_end_to_end_on_the_kits_world()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        Assert.True(kiln.Run(() => Capabilities.Is("kiln.terrain")));
        Assert.True(kiln.Run(() => Capabilities.Is("terrain.overlays")), kiln.Run(() => Capabilities.Why("terrain.overlays")));
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Reserved), kiln.Run(() => (Capabilities.Get("terrain.baked").State, Capabilities.Get("terrain.baked").Reason)));
        Assert.Equal((CapabilityState.Unavailable, CapabilityReason.Reserved), kiln.Run(() => (Capabilities.Get("terrain.biomes").State, Capabilities.Get("terrain.biomes").Reason)));

        var events = new List<TerrainChangedEvent>();
        void On(TerrainChangedEvent e) => events.Add(e);
        Terrain.Changed += On;
        try
        {
            var seen = Wait(kiln, () => Terrain.Inspect(Vein()));
            Assert.Equal((true, TerrainState.Completed, 1024L, 2), (seen.Ok, seen.Would, seen.Cells, seen.Blocks));
            Assert.Empty(kiln.Terrain.Writes);

            var r = Wait(kiln, () => Terrain.Apply(Vein(), new TerrainApplyOptions { CellsPerTick = 512 }));
            Assert.Equal((true, TerrainState.Completed, 1024L, 2), (r.Ok, r.State, r.ChangedCells, r.Batches));
            Assert.Equal(Voxel.Of(12), kiln.Terrain.Get(new CellPos(70, 98, 66)));
            Assert.Equal(2, kiln.Terrain.Writes.Count);
            Assert.Equal(("kiln", "terrain vein v1", 512L), (kiln.Terrain.Writes[0].Mod, kiln.Terrain.Writes[0].Label, kiln.Terrain.Writes[0].CellsChanged));
            Assert.Equal(2, events.Count);
            var info = Assert.Single(kiln.Run(() => Terrain.Applied));
            Assert.Equal(("vein", 1, true, 2), (info.Plan, info.Version, info.Complete, info.Blocks));

            Assert.Equal(TerrainState.AlreadyApplied, Wait(kiln, () => Terrain.Apply(Vein())).State);
            kiln.Terrain.Set(new CellPos(66, 98, 66), Voxel.Air);              // a player digs
            var up = Wait(kiln, () => Terrain.Apply(Vein(2, 20)));
            Assert.Equal(TerrainState.Conflict, up.State);
            Assert.Equal(new CellBox(64, 96, 64, 8, 8, 8), Assert.Single(up.Conflicts).Block);
            Assert.Equal(Voxel.Of(12), kiln.Terrain.Get(new CellPos(65, 98, 66)));
            Assert.Equal(Voxel.Of(20), kiln.Terrain.Get(new CellPos(73, 98, 66)));

            kiln.Terrain.WorldId = "another-world";
            Assert.Empty(kiln.Run(() => Terrain.Applied));
            kiln.Terrain.WorldId = "fake-world";
            Assert.True(kiln.Run(() => Terrain.Forget("vein")));
            Assert.Empty(kiln.Run(() => Terrain.Applied));
        }
        finally
        {
            Terrain.Changed -= On;
        }
    }

    [Fact]
    public void The_kits_world_refuses_a_lost_ledger_and_accepts_a_first_install_over_matching_ground()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        // never had it: ground that already holds the result (built by hand) is a first install
        for (var z = 0; z < Box.SizeZ; z++)
        for (var y = 0; y < Box.SizeY; y++)
        for (var x = 0; x < Box.SizeX; x++)
            kiln.Terrain.Set(new CellPos(Box.X + x, Box.Y + y, Box.Z + z), Voxel.Of(12));
        var first = Wait(kiln, () => Terrain.Apply(Vein()));
        Assert.Equal((true, TerrainState.Completed, 0L), (first.Ok, first.State, first.ChangedCells));
        Assert.Equal(["vein"], kiln.Terrain.Witnessed("kiln"));

        // lost before any save: the record never reached the world file, so a first install again
        Assert.True(kiln.Terrain.LoseLedger("kiln"));
        Assert.Equal(TerrainState.Completed, Wait(kiln, () => Terrain.Apply(Vein())).State);

        // saved, then lost (the world's Kiln data gone): refused, nothing written, also where a player dug since
        var revision = kiln.Terrain.Revision;
        kiln.Terrain.SaveWorld();
        Assert.Equal(revision + 1, kiln.Terrain.Revision);
        kiln.Terrain.Set(new CellPos(66, 98, 66), Voxel.Air);
        Assert.True(kiln.Terrain.LoseLedger("kiln", wholeWorldData: true));
        var writes = kiln.Terrain.Writes.Count;
        var lost = Wait(kiln, () => Terrain.Apply(Vein()));
        Assert.Equal((false, TerrainState.Refused, 0L), (lost.Ok, lost.State, lost.ChangedCells));
        Assert.StartsWith("ownership lost: this world had plan 'vein'", lost.Reason);
        Assert.Contains("this world has no Kiln data that could be read", lost.Reason);
        Assert.Equal(TerrainState.Refused, Wait(kiln, () => Terrain.Inspect(Vein())).Would);
        Assert.Equal(writes, kiln.Terrain.Writes.Count);
        Assert.Equal(Voxel.Air, kiln.Terrain.Get(new CellPos(66, 98, 66)));

        // another world of the same harness never had it
        kiln.Terrain.WorldId = "another-world";
        Assert.Equal(TerrainState.Completed, Wait(kiln, () => Terrain.Apply(Vein())).State);
    }

    [Fact]
    public void The_kits_world_puts_transient_cells_back_at_a_restart_and_keeps_cells_changed_since()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        var cells = new byte[Box.Count];
        Array.Fill(cells, (byte)1);
        var flash = new TerrainPatch("flash", 1, Box, new TerrainVoxelVolume(cells), [new TerrainPaletteEntry(12)], TerrainPersistence.Transient);
        var kept = new TerrainPatch("kept", 1, new CellBox(64, 96, 96, 8, 8, 8), new TerrainVoxelVolume([.. Enumerable.Repeat((byte)1, 512)]), [new TerrainPaletteEntry(20)]);
        Assert.Equal(TerrainState.Completed, Wait(kiln, () => Terrain.Apply(flash)).State);
        Assert.Equal(TerrainState.Completed, Wait(kiln, () => Terrain.Apply(kept)).State);
        var ground = new CellPos(66, 97, 66);      // stone below y 100
        var air = new CellPos(70, 102, 66);        // air above
        var dug = new CellPos(72, 98, 66);
        Assert.Equal(Voxel.Of(12), kiln.Terrain.Get(ground));
        Assert.Equal(Voxel.Of(12), kiln.Terrain.Get(air));
        kiln.Terrain.Set(dug, Voxel.Air);          // a player digs a transient cell: that change stays

        kiln.Terrain.Restart();
        Assert.Equal(Voxel.Of(1), kiln.Terrain.Get(ground));
        Assert.Equal(Voxel.Air, kiln.Terrain.Get(air));
        Assert.Equal(Voxel.Air, kiln.Terrain.Get(dug));
        Assert.Equal(Voxel.Of(20), kiln.Terrain.Get(new CellPos(66, 98, 98)));   // the kept plan stays
        Assert.Equal(TerrainState.AlreadyApplied, Wait(kiln, () => Terrain.Apply(kept)).State);

        // applied again after the restart, then a kept write over part of it: those cells are meant to stay
        Assert.Equal(TerrainState.Completed, Wait(kiln, () => Terrain.Apply(flash)).State);
        var over = new TerrainPatch("over", 1, new CellBox(64, 96, 64, 8, 8, 8), new TerrainVoxelVolume([.. Enumerable.Repeat((byte)1, 512)]), [new TerrainPaletteEntry(30)]);
        Assert.Equal(TerrainState.Completed, Wait(kiln, () => Terrain.Apply(over)).State);
        kiln.Terrain.Restart();
        Assert.Equal(Voxel.Of(30), kiln.Terrain.Get(ground));          // under the kept write: stays
        Assert.Equal(Voxel.Of(30), kiln.Terrain.Get(air));
        Assert.Equal(Voxel.Air, kiln.Terrain.Get(new CellPos(74, 102, 66)));   // the rest of the transient patch: back
    }

    [Fact]
    public void An_edit_made_inside_the_write_on_the_kits_world_is_left_alone()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        var foreign = new CellPos(66, 98, 66);
        var edited = false;
        kiln.Terrain.Editing = _ =>
        {
            if (edited) return;
            edited = true;
            kiln.Terrain.Set(foreign, Voxel.Of(7));
        };
        var r = Wait(kiln, () => Terrain.Apply(Vein()));
        Assert.Equal((TerrainState.Conflict, 512L), (r.State, r.ChangedCells));
        Assert.Equal(new TerrainConflict(TerrainConflictKind.PlayerEdit, new CellBox(64, 96, 64, 8, 8, 8)), Assert.Single(r.Conflicts));
        Assert.Equal(Voxel.Of(7), kiln.Terrain.Get(foreign));
        Assert.Equal(Voxel.Of(1), kiln.Terrain.Get(new CellPos(65, 98, 66)));     // the rest of that block: the ground as it was
        Assert.Equal(Voxel.Of(12), kiln.Terrain.Get(new CellPos(73, 98, 66)));
        Assert.Equal(new CellBox(72, 96, 64, 8, 8, 8), Assert.Single(kiln.Terrain.Writes).Box);
        Assert.Equal((1, 1), (kiln.Run(() => Terrain.Applied)[0].Blocks, kiln.Run(() => Terrain.Applied)[0].GivenUp));
    }

    [Fact]
    public void A_base_and_tiles_that_are_not_there_are_what_the_test_says()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        kiln.Terrain.AddBase(new CellBox(66, 90, 60, 4, 20, 20));
        var r = Wait(kiln, () => Terrain.Apply(Vein()));
        Assert.Equal(TerrainState.Conflict, r.State);
        Assert.Equal(TerrainConflictKind.BaseZone, Assert.Single(r.Conflicts).Kind);
        kiln.Terrain.Loaded = false;
        var off = Wait(kiln, () => Terrain.Apply(Vein() with { Id = "other", Region = Box.Offset(new CellPos(64, 0, 0)) }));
        Assert.Equal(TerrainState.Partial, off.State);
        Assert.Throws<ArgumentException>(() => kiln.Terrain.AddBase(default));
    }

    [Fact]
    public void A_new_harness_starts_with_untouched_ground_and_no_ledger()
    {
        using (var first = new Kiln.TestKit.KilnHarness())
        {
            first.Step(2);
            Assert.Equal(TerrainState.Completed, Wait(first, () => Terrain.Apply(Vein())).State);
        }
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        Assert.Equal(Voxel.Of(1), kiln.Terrain.Get(new CellPos(70, 98, 66)));
        Assert.Empty(kiln.Run(() => Terrain.Applied));
        Assert.Empty(kiln.Terrain.Writes);
    }

    [Fact]
    public void An_unloaded_mod_does_not_keep_receiving_terrain_changes()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        var mod = kiln.Load<TerrainFixture>(new Kiln.TestKit.ModManifest("terrain-listener"));
        kiln.Step(2);
        var received = 0;
        void On(TerrainChangedEvent _) => received++;
        kiln.As(mod, () => Terrain.Changed += On);
        try
        {
            kiln.Unload(mod, checkCollected: false);
            Wait(kiln, () => Terrain.Apply(Vein()));
            Assert.Equal(0, received);
        }
        finally { Terrain.Changed -= On; }
    }

    [Fact]
    public async Task A_mod_reload_releases_an_interrupted_apply_so_its_record_can_resume()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        var mod = kiln.Load<TerrainFixture>(new Kiln.TestKit.ModManifest("terrain-fixture"));
        kiln.Step(2);
        var first = kiln.As(mod, () => Terrain.Apply(Vein(), new TerrainApplyOptions { CellsPerTick = 512 }));
        Assert.False(first.IsCompleted);
        kiln.Reload(mod, checkCollected: false);
        var resumed = kiln.As(mod, () => Terrain.Apply(Vein(), new TerrainApplyOptions { CellsPerTick = 512 }));
        kiln.StepUntil(() => resumed.IsCompleted, 20);
        Assert.Equal(TerrainState.Completed, (await resumed).State);
        Assert.Equal(2, kiln.Terrain.Writes.Count);
    }

    [Fact]
    public async Task Inspect_can_run_with_writes_disabled_but_wrong_thread_calls_are_refused()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        kiln.Capabilities.Override("terrain.overlays", false, "writes disabled");
        Assert.True(Wait(kiln, () => Terrain.Inspect(Vein())).Ok);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Terrain.Inspect(Vein()));
        Assert.Equal("vein", TerrainPatch.FromJson(Vein().ToJson()).Id);
    }

    [Fact]
    public void A_row_that_is_off_throws_by_its_name_and_a_bad_argument_is_a_bad_argument_first()
    {
        using var kiln = new Kiln.TestKit.KilnHarness();
        kiln.Step(2);
        kiln.Capabilities.Override("terrain.overlays", false, "switched off by the test");
        Assert.Equal("terrain.overlays", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => (object)Terrain.Apply(Vein()))).Capability);
        Assert.Equal("terrain.overlays", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Terrain.Forget("vein"))).Capability);
        Assert.Equal("terrain.overlays", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Terrain.Applied)).Capability);
        Assert.Empty(kiln.Terrain.Writes);
        Assert.Throws<ArgumentException>(() => kiln.Run(() => (object)Terrain.Apply(Vein() with { Version = 0 })));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => (object)Terrain.Apply(Vein(), new TerrainApplyOptions { CellsPerTick = 1 })));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Terrain.Forget("No Such Id")));
        kiln.Capabilities.Override("kiln.terrain", false, "switched off by the test");
        Assert.Equal("kiln.terrain", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => (object)Terrain.Inspect(Vein()))).Capability);
    }
}

public sealed class TerrainFixture : Mod;
