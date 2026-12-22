// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class SchematicSiteTests
{
    // Three by two, two high. An off-centre anchor, two bearing points, an open door,
    // a back wall made of an unpainted block, and an off-centre stool.
    private static readonly CellPos Target = new(65, 102, 64);
    private static readonly VoxelGrid Grid = new(.5, default, 20480, 20480, 256, 6) { BlockEdge = 8 };
    private static readonly Guid Stool = new("a31c4fc0-86f3-43ed-abd6-4d8a226460fb");
    private static readonly Voxel Wood = Voxel.Of(154, 0);
    private static Schematic House() => new(3, 2, 2,
        [Wood, Wood, Wood, Wood, default, default, Wood, Wood, Wood, Wood, Wood, default],
        [new(Stool, "Stool", new Vector3(1.25f, .75f, .75f), Quaternion.Identity, 71)], new(1, 0, 0));

    private static SchematicSiteOptions Options()
    {
        var clear = new bool[12]; clear[4] = true;
        var supports = new bool[12]; supports[0] = supports[8] = true;
        return new()
        {
            Clearance = clear, Supports = supports, MaxDepth = 2, SupportMaterial = 155,
            PropBounds = [new(new(1.1, .5, .6), new(1.4, .9, .9))],
        };
    }

    private static Voxel? Ground(CellPos p) => p.Y < 100 ? Voxel.Of(1) : Voxel.Air;
    private static SchematicSitePlan Plan(SchematicSiteOptions? options = null, Func<CellPos, Voxel?>? read = null) =>
        SchematicSitePlan.Create(House(), Target, options ?? Options(), Grid, 8192, read ?? Ground);

    [Fact]
    public void Hillside_stops_on_the_first_bearing_cell_and_does_not_clear_exterior_air()
    {
        var plan = Plan(read: p => p switch
        {
            (64, 101, 64) => Wood,
            (65, 103, 64) or (66, 103, 64) => Voxel.Of(2),
            _ => Ground(p),
        });
        Assert.True(plan.Ok, plan.Reason);
        Assert.Equal(new CellBox(64, 102, 64, 3, 2, 2), plan.Box);
        Assert.Equal(new CellBox(64, 100, 64, 3, 4, 2), plan.Bounds);
        Assert.Equal(new[] { 0, 2 }, plan.Columns.Select(c => c.Depth));
        Assert.Equal(new CellPos(66, 99, 65), plan.Columns[1].End);
        Assert.Equal(2, plan.UntouchedAir);
        Assert.Equal(9, plan.StructuralWrites);
        Assert.Equal(2, plan.SupportWrites);
        Assert.Equal(1, plan.ClearanceWrites);
        Assert.Equal(12, plan.Writes.Count);
        Assert.Equal(new CellPos(65, 103, 64), Assert.Single(plan.Writes, c => c.Kind == SiteCellKind.Clearance).Cell);
        Assert.DoesNotContain(plan.Writes, c => c.Cell == new CellPos(66, 103, 64));
        Assert.Equal(2, plan.Materials[155]);
        Assert.Equal(new WorldPosition(33.25, 51.75, 32.75), Assert.Single(plan.Props).Position);
    }

    [Fact]
    public void A_column_cannot_tunnel_through_a_partial_obstacle_or_guess_at_unloaded_ground()
    {
        foreach (var obstacle in new Voxel?[] { Voxel.Of(4, 23), null })
        {
            var plan = Plan(read: p =>
            {
                Assert.False(p is (64, < 101, 64));
                return p == new CellPos(64, 101, 64) ? obstacle : Ground(p);
            });
            Assert.False(plan.Ok);
            Assert.Contains(plan.Conflicts, c => c.Cell == new CellPos(64, 101, 64));
        }
        Assert.False(Plan(Options() with { MaxDepth = 1 }).Ok);
        Assert.False(Plan(Options() with { MaxWrites = 12 }).Ok);
        Assert.True(Plan(Options() with { MaxWrites = 13 }).Ok);
    }

    [Fact]
    public void Rotation_maps_masks_anchor_offset_and_furniture_and_identity_covers_even_no_ops()
    {
        var o = Options() with { Rotation = 1, Offset = new(2, 0, 1) };
        var plan = Plan(o);
        Assert.True(plan.Ok, plan.Reason);
        Assert.Equal(new CellBox(67, 102, 64, 2, 2, 3), plan.Box);
        Assert.Equal(new CellPos(67, 103, 65), Assert.Single(plan.Cells, c => c.Kind == SiteCellKind.Clearance).Cell);
        Assert.Equal(new CellPos(67, 102, 66), plan.Columns[0].Floor);
        Assert.Equal(new WorldPosition(34.25, 51.75, 32.25), plan.Props[0].Position);
        Assert.Equal(new WorldAabb(new(34.1, 51.5, 32.1), new(34.4, 51.9, 32.4)), plan.Props[0].Bounds);
        Assert.Equal(House().Rotated(1).Props[0].Rotation, plan.Props[0].Rotation);
        Assert.Equal(plan.Id, Plan(o).Id);
        Assert.NotEqual(plan.Id, Plan(o with { PolicyId = "v2" }).Id);
        Assert.NotEqual(plan.Id, Plan(o with { MaxDepth = 3 }).Id);
        Assert.NotEqual(plan.Id, Plan(o with { SupportMaterial = 156 }).Id);
        o.Clearance![4] = false;
        Assert.NotEqual(plan.Id, Plan(o).Id);
        Assert.Single(plan.Cells, c => c.Kind == SiteCellKind.Clearance);
        var include = Enumerable.Repeat(true, 12).ToArray();
        include[1] = false;
        Assert.Equal(8, Plan(o with { Included = include }).StructuralWrites);
        include[0] = false;
        Assert.False(Plan(o with { Included = include }).Ok);
        o.Clearance[0] = true;
        Assert.False(Plan(o).Ok);
        Assert.False(Plan(o with { Clearance = new bool[1] }).Ok);
    }

    [Fact]
    public void Invalid_inputs_and_off_box_furniture_never_turn_into_permission()
    {
        Assert.False(Plan(Options() with { Offset = new(int.MaxValue, 0, 0) }).Ok);
        Assert.False(Plan(Options() with { Offset = new(0, 8090, 0) }).Ok);
        Assert.False(Plan(Options() with { SupportMaterial = 0 }).Ok);
        Assert.False(Plan(Options() with { PropBounds = null }).Ok);
        Assert.False(Plan(Options() with { MaxProps = 0 }).Ok);
        Assert.False(Plan(Options() with { InBases = true }).Ok);
        Assert.False(Plan(Options() with { PropBounds = [new(new(1.1, .5, .6), new(double.MaxValue, .9, .9))] }).Ok);
        Assert.False(Plan(Options() with { PropBounds = [new(new(1.1, .5, .6), new(1.75, .9, .9))] },
            p => p == new CellPos(67, 103, 65) ? Wood : Ground(p)).Ok);
        Assert.True(Plan(Options() with { MaxDepth = int.MaxValue }).Ok);
        var floor = new Schematic(1, 1, 1, [Wood]);
        var drop = new SchematicSiteOptions { Supports = [true], SupportMaterial = 155, MaxDepth = 100 };
        Assert.False(SchematicSitePlan.Create(floor, default, drop, Grid, 8192, Ground).Ok);
        var blocked = Plan(read: p => p == Target ? Voxel.Of(156, 0) : Ground(p));
        Assert.Contains(blocked.Conflicts, c => c.Code == "Occupied");
    }

    // Kiln 1.0: a late ApplySite writes nothing (it writes without the editing gate, so its transaction alone would not stop it).
    [Fact]
    public void A_late_ApplySite_writes_nothing()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        // (no native owner: the fake table advertises the zone row, not the by-owner rows a mod with one would call)
        var mod = HostAccess.CreateContext(new ModInfo("late-site", "late-site", "1.0.0", Path.GetTempPath()), 0, Path.GetTempPath());
        kit.Run(() =>
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = mod;
            SchematicSitePlan plan;
            try { plan = Build.PlanSite(House(), Target, Options()); }
            finally { ModContext.CurrentMod = outer; }
            Assert.True(plan.Ok, plan.Reason);
            FakeBuildTable.ResetCounts();
            LateCalls.LateCall(mod, () => Assert.Equal("Unloaded", Build.ApplySite(plan).Conflict?.Code),
                () => $"{FakeBuildTable.Commits} {FakeBuildTable.LastPlaced} {Build.History().Count}",
                LateCallShapes.OnTick | LateCallShapes.NullUnderFlow);
        });
    }

    private sealed class SiteWorld : IDisposable
    {
        public KilnHarness Kit { get; }
        public SiteWorld()
        {
            FakeBuildTable.ZoneRows(true);
            Kit = new KilnHarness();
            Kit.Step(2);
            FakeBuildTable.Reset();
            Kit.Capabilities.Override(Build.PlacementCapability, true);
            Kit.Capabilities.Override("build.prop_collider_bounds", true);
            Kit.Capabilities.Override("build.props_overlap_collider", true);
            Kit.SetPropBounds([]);
            Build.OfflineSiteDenial = (_, _, _, _) => 0;
        }
        public void Dispose()
        {
            Build.OfflineSiteDenial = null;
            Kit.Dispose();
            FakeBuildTable.Reset();
            FakeBuildTable.ZoneRows(false);
        }
    }

    private static void Put(CellPos p, Voxel v) =>
        Build.Write(new(p.X, p.Y, p.Z, 1, 1, 1), [v], new() { Journal = false });

    [Theory]
    [InlineData(100, 0)]
    [InlineData(102, 0)]
    [InlineData(102, 1)]
    [InlineData(102, 2)]
    [InlineData(102, 3)]
    public async Task Server_plan_matches_the_exact_changes_and_one_undo_restores_the_house_site(int height, int rotation)
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var target = Target with { Y = height };
        var opts = Options() with { Rotation = rotation };
        var house = House();
        var rotated = house.Rotated(rotation);
        var door = target with { Y = height + 1 };
        var outside = door + (rotation switch { 1 => new CellPos(0, 0, -1), 2 => new(-1, 0, 0), 3 => new(0, 0, 1), _ => new(1, 0, 0) });
        var beforeProp = FakeBuildTable.LastPlaced;
        var plan = kit.Run(() =>
        {
            Put(door, Voxel.Of(8));
            Put(outside, Voxel.Of(5));
            FakeBuildTable.ResetCounts();
            return Build.PlanSite(house, target, opts);
        });
        Assert.True(plan.Ok, plan.Reason);
        Assert.Equal(0, FakeBuildTable.Commits);
        Assert.Equal(beforeProp, FakeBuildTable.LastPlaced);
        Assert.Equal(target - rotated.Anchor, plan.Box.Min);
        Assert.Equal(height == 100 ? 0 : 4, plan.SupportWrites);
        var original = kit.Run(() => Build.Read(plan.Footprint));
        var expected = original.ToArray();
        foreach (var c in plan.Writes)
        {
            var p = c.Cell - plan.Footprint.Min;
            expected[plan.Footprint.Index(p.X, p.Y, p.Z)] = c.After!.Value;
        }
        var result = kit.Run(() => Build.ApplySite(plan));
        Assert.True(result.Ok, result.Reason);
        Assert.Equal(plan.Writes.ToArray(), result.Applied);
        Assert.Equal(plan.Writes.Count, FakeBuildTable.LastWriteAddressed);
        Assert.Equal(expected, kit.Run(() => Build.Read(plan.Footprint)));
        Assert.Equal(Voxel.Of(5), FakeBuildTable.Get(outside));
        Assert.Equal(Voxel.Air, FakeBuildTable.Get(door));
        var id = Assert.Single(result.Props);
        var prop = kit.Run(() => Build.Prop(id));
        Assert.Equal(plan.Props[0].Position, prop!.Position);
        Assert.Equal(plan.Props[0].Rotation, prop.Rotation);
        Assert.True(result.JournalId > 0);
        var undo = await kit.Run(() => Build.UndoEntry(result.JournalId));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(original, kit.Run(() => Build.Read(plan.Footprint)));
        Assert.Null(kit.Run(() => Build.Prop(id)));
        Assert.Equal(plan.Id, kit.Run(() => Build.PlanSite(house, target, opts)).Id);
    }

    [Theory]
    [InlineData(64, 99, 64)]  // support endpoint
    [InlineData(64, 101, 64)] // new column
    [InlineData(65, 103, 64)] // already clear door
    [InlineData(66, 103, 65)] // stool clearance
    [InlineData(66, 102, 64)] // structure
    public void An_editing_handler_changing_a_dependency_refuses_every_write(int x, int y, int z)
    {
        using var world = new SiteWorld();
        world.Kit.Run(() =>
        {
            var plan = Build.PlanSite(House(), Target, Options());
            Assert.True(plan.Ok, plan.Reason);
            using var editing = Events.On<BuildEditingEvent>(e =>
            {
                if (e.Kind == BuildEditKind.Paste) Put(new(x, y, z), Voxel.Of(6));
            });
            var result = Build.ApplySite(plan);
            Assert.Equal("Changed", result.Conflict?.Code);
            Assert.Equal(0, result.JournalId);
            Assert.Equal(1, FakeBuildTable.Commits);
            Assert.Empty(result.Props);
        });
    }

    [Fact]
    public void Overhang_and_chest_extents_are_checked_again_after_preview_and_no_items_are_destroyed()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var plan = kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(plan.Ok, plan.Reason);
        var cellar = new WorldPosition(32.25, 50.25, 32.25);
        Build.OfflineSiteDenial = (actor, low, high, actions) =>
            actor == Gameplay.Unowned && actions.HasFlag(GameplayActions.Terraform) && new WorldAabb(low, high).Contains(cellar)
                ? 7u : 0;
        Assert.Equal("Protected", kit.Run(() => Build.ApplySite(plan)).Conflict?.Code);
        Build.OfflineSiteDenial = (_, _, _, _) => 0;
        var chest = Guid.NewGuid();
        var items = (FakeJournalItems)JournalItems.IO;
        items.ContainerTemplates.Add(chest);
        var id = kit.Run(() => Build.PlaceProp(chest, new(31, 50, 32), options: new() { Journal = false }));
        items.Put(id, 0, new(123), 7);
        var placed = kit.Run(() => Build.Prop(id))!;
        kit.SetPropBounds([new(placed, null, null, "")
        {
            ColliderKnown = true, Collider = new(new(31, 50, 32), new(32.2, 50.4, 32.4)), Parts = 1,
        }]);
        var result = kit.Run(() => Build.ApplySite(plan));
        Assert.Equal("Occupied", result.Conflict?.Code);
        Assert.Equal(id, result.Conflict?.Prop);
        Assert.Equal(placed, kit.Run(() => Build.Prop(id)));
        Assert.Equal(7, items.Of(id).Slots[0].Count);
        Assert.Equal(0, FakeBuildTable.Commits);
    }

    [Theory]
    [InlineData("Entries")]
    [InlineData("Cells")]
    [InlineData("Server")]
    [InlineData("Granted")]
    [InlineData("Zone")]
    [InlineData("Base")]
    [InlineData("Tiles")]
    [InlineData("Coverage")]
    [InlineData("Prop")]
    [InlineData("Cancel")]
    public void Losing_authority_or_history_in_the_event_is_harmless(string change)
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        kit.Run(() =>
        {
            var grant = true;
            var opts = Options() with { PolicyId = "grant-v1", Authorize = _ => grant ? null : "revoked" };
            var plan = Build.PlanSite(House(), Target, opts);
            Assert.True(plan.Ok, plan.Reason);
            var last = FakeBuildTable.LastPlaced;
            var previous = Build.HistoryDepth();
            var budget = Build.JobSettings;
            using var on = Events.On<BuildEditingEvent>(e =>
            {
                Assert.Equal(plan.Footprint, e.Box);
                switch (change)
                {
                    case "Entries": Build.ConfigureHistory(previous with { Entries = 0 }); break;
                    case "Cells": Build.ConfigureHistory(previous with { Cells = plan.Bounds.Count - 1 }); break;
                    case "Server": Build.ConfigureJobs(budget with { HistoryCells = 0 }); break;
                    case "Granted": grant = false; break;
                    case "Zone": FakeBuildTable.ZoneAnswer = 4; break;
                    case "Base": FakeBuildTable.WaterBases = [new(new(4111), new(32.25, 50.25, 32.25), new(.1f), false)]; break;
                    case "Tiles": FakeBuildTable.Loaded = false; break;
                    case "Coverage": kit.SetPropBounds([], resident: false); break;
                    case "Prop": FakeBuildTable.DenyDryProp = true; break;
                    case "Cancel": e.Cancel(); break;
                }
            });
            try
            {
                var result = Build.ApplySite(plan);
                var code = change switch
                {
                    "Entries" or "Cells" or "Server" => "History",
                    "Zone" or "Base" => "Protected",
                    "Granted" => "Denied", "Tiles" => "Unloaded", "Cancel" => "Canceled", _ => change,
                };
                Assert.Equal(code, result.Conflict?.Code);
                Assert.Empty(result.Applied);
                Assert.Empty(result.Props);
                Assert.Equal(0, result.JournalId);
                Assert.Equal(0, FakeBuildTable.Commits);
                Assert.Equal(last, FakeBuildTable.LastPlaced);
            }
            finally
            {
                Build.ConfigureHistory(previous);
                Build.ConfigureJobs(budget);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Writer_fault_reports_only_observed_cells_and_keeps_a_guarded_inverse(bool interruptedReadback)
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var plan = kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(plan.Ok, plan.Reason);
        var before = kit.Run(() => Build.Read(plan.Footprint));
        FakeBuildTable.FailAfterFirstCell = !interruptedReadback;
        FakeBuildTable.LoseReadback = interruptedReadback;
        var result = kit.Run(() => Build.ApplySite(plan));
        Assert.False(result.Ok);
        Assert.True(result.JournalId > 0);
        Assert.Empty(result.Props);
        FakeBuildTable.Loaded = true;
        FakeBuildTable.LoseReadback = false;
        if (interruptedReadback)
        {
            Assert.Empty(result.Applied);
            Assert.Equal(plan.Writes.ToArray(), result.Unverified);
        }
        else
        {
            Assert.Empty(result.Unverified);
            Assert.Equal(Assert.Single(plan.Writes, c => FakeBuildTable.Get(c.Cell) == c.After), Assert.Single(result.Applied));
        }
        var undo = await kit.Run(() => Build.UndoEntry(result.JournalId));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(before, kit.Run(() => Build.Read(plan.Footprint)));
    }

    [Fact]
    public async Task Second_prop_refusal_keeps_only_the_first_entity_and_the_written_voxels_in_one_entry()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var s = House();
        var house = new Schematic(3, 2, 2, s.Cells.ToArray(),
            [s.Props[0], s.Props[0] with { Offset = new(1.25f, .75f, .25f) }], s.Anchor);
        var opts = Options() with { PropBounds = [Options().PropBounds![0], new(new(1.1, .5, .1), new(1.4, .9, .4))] };
        var plan = kit.Run(() => Build.PlanSite(house, Target, opts));
        Assert.True(plan.Ok, plan.Reason);
        FakeBuildTable.FailPlaceAfter = 1;
        var result = kit.Run(() => Build.ApplySite(plan));
        Assert.False(result.Ok);
        Assert.Equal(plan.Writes.ToArray(), result.Applied);
        var only = Assert.Single(result.Props);
        Assert.NotNull(kit.Run(() => Build.Prop(only)));
        Assert.True(result.JournalId > 0);
        var undo = await kit.Run(() => Build.UndoEntry(result.JournalId));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Null(kit.Run(() => Build.Prop(only)));
        Assert.All(plan.Writes, c => Assert.Equal(c.Before, FakeBuildTable.Get(c.Cell)));
    }

    [Fact]
    public void A_snapshot_or_a_plan_from_another_session_cannot_authorize_a_write()
    {
        SchematicSitePlan old;
        using (var world = new SiteWorld()) old = world.Kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(old.Ok, old.Reason);
        using var other = new SiteWorld();
        Assert.Equal("Session", other.Kit.Run(() => Build.ApplySite(old)).Conflict?.Code);
        Assert.Equal("Session", other.Kit.Run(() => Build.ApplySite(Plan())).Conflict?.Code);
        Assert.Equal(0, FakeBuildTable.Commits);
    }

    [Fact]
    public async Task V1_replace_merge_and_place_once_keep_their_original_masks_hash_and_key()
    {
        FakeBuildTable.ZoneRows(false);
        using var kit = new KilnHarness();
        var mod = kit.Load<TerrainFixture>(new ModManifest("site-legacy"));
        kit.Step(2);
        FakeBuildTable.Reset();
        var s = new Schematic(3, 1, 1, [Voxel.Of(2), Voxel.Air, Wood], anchor: new(0, 0, 0));
        var bytes = s.ToBytes();
        var hash = s.Hash;
        var opts = new SchematicSiteOptions { Clearance = [false, true, false] };
        Assert.True(SchematicSitePlan.Create(s, Target, opts, Grid, 8192, Ground).Ok);
        Assert.Equal(bytes, s.ToBytes());
        Assert.Equal(hash, Schematic.Read(new MemoryStream(bytes)).Hash);
        var left = Target + new CellPos(1, 0, 0);
        var right = Target + new CellPos(2, 0, 0);
        kit.Run(() => { Put(left, Voxel.Of(7)); Put(right, Voxel.Of(8)); });
        var merge = await kit.Run(() => s.PasteAt(Target, new() { Mode = PasteMode.Merge, Journal = false }));
        Assert.True(merge.Ok, merge.Reason);
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(left));
        Assert.Equal(Voxel.Of(8), FakeBuildTable.Get(right)); // old Merge uses fill > 0
        var at = kit.Run(() => Build.CenterOf(Target));
        var first = await kit.As(mod, () => Build.PlaceOnce("old-key", s, at));
        Assert.True(first.Placed, first.Reason);
        Assert.Equal(hash, first.Record!.Hash);
        Assert.Equal(Voxel.Air, FakeBuildTable.Get(left));
        Assert.Equal(Wood, FakeBuildTable.Get(right));
        var repeat = await kit.As(mod, () => Build.PlaceOnce("old-key", House(), at));
        Assert.True(repeat.AlreadyPlaced);
        Assert.Equal(hash, repeat.Record!.Hash);
        Assert.Null(repeat.Paste);
    }

    // 1.0: a paste that respects zones asks about every prop before it writes anything, so a zone (or one that cannot be
    // checked) at a later prop never leaves half a paste behind. Each box is kiln.build's own for a prop.
    [Theory]
    [InlineData(7u, "a protection zone denies the edit (zone 7)")]
    [InlineData(uint.MaxValue, "the protection zones there could not be checked")]
    public async Task A_paste_refused_at_a_later_prop_writes_nothing(uint answer, string reason)
    {
        using var world = new SiteWorld();
        var near = new SchematicProp(Stool, "Stool", new Vector3(.5f, .75f, .25f), Quaternion.Identity, 71);
        var far = near with { Offset = new Vector3(3.5f, .75f, .25f) };
        var s = new Schematic(8, 1, 1, Enumerable.Repeat(Wood, 8).ToArray(), [near, far], new(0, 0, 0));
        var edge = world.Kit.Run(() => Build.CornerOf(Target)).X + 2;
        var asked = 0;
        Build.OfflineSiteDenial = (_, _, high, actions) =>
        {
            Assert.Equal(GameplayActions.Build, actions);
            asked++;
            return high.X > edge ? answer : 0;
        };
        var options = new PasteOptions { Flags = BuildFlags.RespectZones, Actor = new EntityId(7) };

        var refused = await world.Kit.Run(() => s.PasteAt(Target, options));
        Assert.Equal((false, reason), (refused.Ok, refused.Reason));
        Assert.Equal((BuildRefusal.Zone, answer), (refused.Cells.Refusal, refused.Cells.Zone));
        Assert.Equal((0, 0, 0L), (refused.PropsPlaced, FakeBuildTable.Commits, refused.JournalId));
        Assert.Equal(2, asked);

        Build.OfflineSiteDenial = (_, _, _, _) => 0;
        var pasted = await world.Kit.Run(() => s.PasteAt(Target, options));
        Assert.True(pasted.Ok, pasted.Reason);
        Assert.Equal((2, 1), (pasted.PropsPlaced, FakeBuildTable.Commits));

        // a paste that does not respect zones asks nothing
        Build.OfflineSiteDenial = (_, _, _, _) => throw new InvalidOperationException("asked");
        Assert.True((await world.Kit.Run(() => s.PasteAt(Target, new() { Props = true }))).Ok);

        // a server with no zone check (the harness has no kiln.gameplay): refused as the native refuses, never thrown
        Build.OfflineSiteDenial = null;
        var blind = await world.Kit.Run(() => s.PasteAt(Target, options));
        Assert.Equal((BuildRefusal.Zone, uint.MaxValue), (blind.Cells.Refusal, blind.Cells.Zone));
    }

    [Fact]
    public void A_prop_origin_at_the_exclusive_world_edge_is_outside_even_if_its_volume_fits()
    {
        var s = new Schematic(1, 1, 1, [Voxel.Air],
            [new(Stool, "Stool", new(.5f, .25f, .25f), Quaternion.Identity, 71)]);
        var opts = new SchematicSiteOptions { PropBounds = [new(new(.1, .1, .1), new(.5, .4, .4))] };
        var plan = SchematicSitePlan.Create(s, new(Grid.CellsX - 1, 103, 65), opts, Grid, 8192, Ground);
        Assert.Contains(plan.Conflicts, c => c.Code == "Outside");
    }

    [Fact]
    public async Task Native_verification_failure_stops_before_props_even_when_selected_cells_read_back()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var plan = kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(plan.Ok, plan.Reason);
        FakeBuildTable.UnverifiedWrite = true;
        var result = kit.Run(() => Build.ApplySite(plan));
        Assert.Equal("Unverified", result.Conflict?.Code);
        Assert.Empty(result.Props);
        Assert.Equal(plan.Writes.ToArray(), result.Applied);
        FakeBuildTable.UnverifiedWrite = false;
        var undo = await kit.Run(() => Build.UndoEntry(result.JournalId));
        Assert.True(undo!.Complete, undo.Reason);
    }

    [Fact]
    public void A_reused_player_slot_cannot_apply_the_previous_players_plan()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var first = kit.Players.Join("One", 76561198000000191);
        kit.Step();
        var plan = kit.Run(() => Build.PlanSite(House(), Target, Options() with { Actor = first.Entity }));
        Assert.True(plan.Ok, plan.Reason);
        var id = first.Entity;
        first.Leave();
        kit.Step();
        var second = kit.Players.Join("Two", 76561198000000192);
        kit.Step();
        Assert.Equal(id, second.Entity);
        Assert.Equal("Actor", kit.Run(() => Build.ApplySite(plan)).Conflict?.Code);
        Assert.Equal(0, FakeBuildTable.Commits);
    }

    [Fact]
    public async Task An_exterior_change_survives_the_masked_write_and_undo_even_inside_the_write_box()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var plan = kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(plan.Ok, plan.Reason);
        var exterior = new CellPos(66, 103, 64);
        kit.Run(() => Put(exterior, Wood));
        var result = kit.Run(() => Build.ApplySite(plan));
        Assert.True(result.Ok, result.Reason);
        Assert.Equal(Wood, FakeBuildTable.Get(exterior));
        kit.Run(() => Put(exterior, Voxel.Of(7)));
        var undo = await kit.Run(() => Build.UndoEntry(result.JournalId));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(exterior));
    }

    [Fact]
    public async Task A_prop_only_site_checks_its_entire_box_and_needs_a_history_slot()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var house = House();
        var opts = Options() with { Included = new bool[12], Clearance = null, Supports = null,
            PropBounds = [new(new(1.1, .5, .6), new(2, .9, .9))] };
        var plan = kit.Run(() => Build.PlanSite(house, Target, opts));
        Assert.True(plan.Ok, plan.Reason);
        Assert.Empty(plan.Writes);
        var at = new CellPos(67, 103, 65);
        Assert.False(plan.Box.Contains(at));
        Assert.True(plan.Bounds.Contains(at));
        kit.Run(() => Put(at, Wood));
        Assert.Equal("Changed", kit.Run(() => Build.ApplySite(plan)).Conflict?.Code);
        kit.Run(() => Put(at, Voxel.Air));
        var depth = kit.Run(() => Build.HistoryDepth());
        try
        {
            kit.Run(() => Build.ConfigureHistory(depth with { Entries = 0 }));
            Assert.Equal("History", kit.Run(() => Build.ApplySite(plan)).Conflict?.Code);
        }
        finally { kit.Run(() => Build.ConfigureHistory(depth)); }
        var placed = kit.Run(() => Build.ApplySite(plan));
        Assert.True(placed.Ok, placed.Reason);
        var prop = Assert.Single(placed.Props);
        Assert.True(placed.JournalId > 0);
        var undo = await kit.Run(() => Build.UndoEntry(placed.JournalId));
        Assert.True(undo!.Complete, undo.Reason);
        Assert.Null(kit.Run(() => Build.Prop(prop)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Wall_mounted_prop_with_tight_origin_bounds_is_rotationally_invariant(int rotation)
    {
        // Wall at (0,1,0); wall-mounted prop sits in adjacent air cell (1,1,0) with origin on the wall face x=0.5,
        // and a second prop has a float-rounding tight bound on its origin at x=0.3f.
        var cells = new Voxel[12];
        cells[0] = cells[1] = cells[2] = cells[6] = cells[7] = cells[8] = Wood; // bottom floor
        cells[3] = Wood; // wall at (0, 1, 0)
        var torch = new SchematicProp(Stool, "Torch", new Vector3(.5f, .75f, .25f), Quaternion.Identity, 71);
        var tightX = .3f;
        var candle = new SchematicProp(Stool, "Candle", new Vector3(tightX, .6f, .75f), Quaternion.Identity, 71);
        var s = new Schematic(3, 2, 2, cells, [torch, candle], new(1, 0, 0));
        var opts = new SchematicSiteOptions
        {
            Rotation = rotation,
            PropBounds =
            [
                new(new(.5, .6, .1), new(.8, .9, .4)),
                new(new(tightX, .5, .6), new((double)tightX + .3, .9, .9)),
            ],
        };
        var plan = SchematicSitePlan.Create(s, Target, opts, Grid, 8192, Ground);
        Assert.True(plan.Ok, $"rotation {rotation}: {plan.Reason}");
        Assert.Equal(2, plan.Props.Count);
        Assert.Equal(s.Rotated(rotation).Props[0].Rotation, plan.Props[0].Rotation);
        Assert.Equal(s.Rotated(rotation).Props[1].Rotation, plan.Props[1].Rotation);
        Assert.True(plan.Props[0].Bounds.Contains(plan.Props[0].Position));
        Assert.True(plan.Props[1].Bounds.Contains(plan.Props[1].Position));
    }

    [Fact]
    public void Unaligned_write_box_that_exceeds_native_aligned_limits_fails_with_size()
    {
        var strip = Enumerable.Repeat(Wood, 4096).ToArray();
        var wide = new Schematic(4096, 1, 1, strip, anchor: new(0, 0, 0));
        var widePlan = SchematicSitePlan.Create(wide, new(1, 102, 64), new(), Grid, 8192, Ground);
        Assert.False(widePlan.Ok);
        Assert.Contains(widePlan.Conflicts, c => c.Code == "Size");

        // 257x1x257 with two corners and one 61-cell drop: Footprint (257x63x257 = 4,161,087) and WriteBox (4,095,038)
        // fit Build.CheckBox, while the 8-aligned native write box (264x64x264 = 4,460,544) exceeds 4,194,304.
        var slabCells = new Voxel[257 * 257];
        slabCells[0] = Wood;
        slabCells[slabCells.Length - 1] = Wood;
        var supports = new bool[slabCells.Length];
        supports[0] = true;
        var slab = new Schematic(257, 1, 257, slabCells, anchor: new(0, 0, 0));
        var slabOpts = new SchematicSiteOptions { Supports = supports, SupportMaterial = 155, MaxDepth = 61 };
        var slabPlan = SchematicSitePlan.Create(slab, new(1, 102, 1), slabOpts, Grid, 8192,
            p => p.Y <= 40 ? Voxel.Of(1) : Voxel.Air);
        Assert.False(slabPlan.Ok);
        Assert.Contains(slabPlan.Conflicts, c => c.Code == "Size");
    }

    [Theory]
    [InlineData(51.0, true)]    // a zone up to the slab's floor: touching it is not inside
    [InlineData(51.25, false)]  // a quarter metre into it
    public void A_site_is_refused_only_where_its_box_reaches_into_a_zone(double zoneTop, bool allowed)
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var slab = new Schematic(64, 1, 64, Enumerable.Repeat(Wood, 64 * 64).ToArray(), anchor: new(0, 0, 0));
        var questions = 0;
        // the zone: every point below zoneTop; the slab's footprint is y 51 to 51.5
        Build.OfflineSiteDenial = (_, low, _, _) => { questions++; return low.Y <= zoneTop ? 7u : 0; };
        var plan = kit.Run(() => Build.PlanSite(slab, new(64, 102, 64), new()));
        Assert.Equal(allowed, !plan.Conflicts.Any(c => c.Code == "Protected"));
        // one question for the whole footprint; naming the refused cell halves 4,096 cells twelve times
        Assert.InRange(questions, 1, allowed ? 2 : 40);
    }

    [Fact]
    public void A_site_is_neither_planned_nor_placed_without_the_zone_check()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var slab = new Schematic(8, 1, 8, Enumerable.Repeat(Wood, 64).ToArray(), anchor: new(0, 0, 0));
        var plan = kit.Run(() => Build.PlanSite(slab, new(64, 102, 64), new()));
        Assert.True(plan.Ok, plan.Reason);
        Build.OfflineSiteDenial = null;  // kiln.gameplay's own table, which the harness has not
        Assert.Equal("Unavailable", Assert.Single(kit.Run(() => Build.PlanSite(slab, new(64, 102, 64), new())).Conflicts).Code);
        var applied = kit.Run(() => Build.ApplySite(plan));
        Assert.Equal("Unavailable", applied.Conflict?.Code);
        Assert.Empty(applied.Applied);
        Assert.Equal(Voxel.Air, kit.Run(() => Build.Read(new CellBox(64, 102, 64, 1, 1, 1)))[0]);
    }

    [Fact]
    public void A_refused_site_names_the_cell_and_one_too_intricate_says_so()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var slab = new Schematic(8, 1, 8, Enumerable.Repeat(Wood, 64).ToArray(), anchor: new(0, 0, 0));
        var spot = new WorldPosition(34.25, 51.25, 35.75);  // inside cell 68, 102, 71
        Build.OfflineSiteDenial = (_, low, high, _) => new WorldAabb(low, high).Contains(spot) ? 7u : 0;
        var plan = kit.Run(() => Build.PlanSite(slab, new(64, 102, 64), new()));
        Assert.Equal(new CellPos(68, 102, 71), Assert.Single(plan.Conflicts, c => c.Code == "Protected").Cell);
        Build.OfflineSiteDenial = (_, _, _, _) => uint.MaxValue;
        plan = kit.Run(() => Build.PlanSite(slab, new(64, 102, 64), new()));
        Assert.Contains("too intricate", Assert.Single(plan.Conflicts, c => c.Code == "Protected").Reason);
    }

    [Fact]
    public void Stale_or_reconnected_actor_fails_before_editing_event_and_authorization()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var first = kit.Players.Join("One", 76561198000000191);
        kit.Step();
        var authCalls = 0;
        var opts = Options() with { Actor = first.Entity, PolicyId = "actor-v1", Authorize = _ => { authCalls++; return null; } };
        var plan = kit.Run(() => Build.PlanSite(House(), Target, opts));
        Assert.True(plan.Ok, plan.Reason);
        Assert.Equal(1, authCalls);
        var id = first.Entity;

        // Reconnect the SAME SteamId on the same entity slot (new session/serial).
        first.Leave();
        kit.Step();
        var rejoined = kit.Players.Join("One", 76561198000000191);
        kit.Step();
        Assert.Equal(id, rejoined.Entity);

        var editingFired = 0;
        kit.Run(() =>
        {
            using var on = Events.On<BuildEditingEvent>(_ => editingFired++);
            var res = Build.ApplySite(plan);
            Assert.Equal("Actor", res.Conflict?.Code);
        });
        Assert.Equal(0, editingFired);
        Assert.Equal(1, authCalls);

        // Reusing the slot for a different SteamId also fails before BuildEditingEvent and Authorize.
        rejoined.Leave();
        kit.Step();
        var other = kit.Players.Join("Two", 76561198000000192);
        kit.Step();
        Assert.Equal(id, other.Entity);
        kit.Run(() =>
        {
            using var on = Events.On<BuildEditingEvent>(_ => editingFired++);
            var res = Build.ApplySite(plan);
            Assert.Equal("Actor", res.Conflict?.Code);
        });
        Assert.Equal(0, editingFired);
        Assert.Equal(1, authCalls);
        Assert.Equal(0, FakeBuildTable.Commits);
    }

    [Fact]
    public async Task Lost_readback_posts_unverified_event_and_partial_undo_leaves_unwritten_later_changes_alone()
    {
        using var world = new SiteWorld();
        var kit = world.Kit;
        var plan = kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(plan.Ok, plan.Reason);
        BuildEditEvent? seen = null;
        var lost = kit.Run(() =>
        {
            using var on = Events.On<BuildEditEvent>(e => seen = e);
            FakeBuildTable.LoseReadback = true;
            return Build.ApplySite(plan);
        });
        FakeBuildTable.Loaded = true;
        FakeBuildTable.LoseReadback = false;
        Assert.Equal("Unverified", lost.Conflict?.Code);
        Assert.NotNull(seen?.Result);
        Assert.False(seen!.Result!.Verified);
        var undo1 = await kit.Run(() => Build.UndoEntry(lost.JournalId));
        Assert.True(undo1!.Complete, undo1.Reason);

        // Partial write: fault after first cell, then edit both an exterior cell and an unwritten planned cell.
        var plan2 = kit.Run(() => Build.PlanSite(House(), Target, Options()));
        Assert.True(plan2.Ok, plan2.Reason);
        FakeBuildTable.FailAfterFirstCell = true;
        var partial = kit.Run(() => Build.ApplySite(plan2));
        Assert.False(partial.Ok);
        var written = Assert.Single(partial.Applied);
        var unwritten = plan2.Writes.First(c => c.Cell != written.Cell);
        var exterior = new CellPos(66, 103, 64);
        kit.Run(() => { Put(exterior, Voxel.Of(7)); Put(unwritten.Cell, Voxel.Of(9)); });
        var undo2 = await kit.Run(() => Build.UndoEntry(partial.JournalId));
        Assert.True(undo2!.Complete, undo2.Reason);
        Assert.Equal(written.Before, FakeBuildTable.Get(written.Cell));
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(exterior));
        Assert.Equal(Voxel.Of(9), FakeBuildTable.Get(unwritten.Cell));
    }

    [Fact]
    public void Negative_zero_coordinates_produce_the_same_plan_identity()
    {
        var negGrid = Grid with { Origin = new(-0.0, -0.0, -0.0) };
        var posPlan = SchematicSitePlan.Create(House(), Target, Options(), Grid, 8192, Ground);
        var negPlan = SchematicSitePlan.Create(House(), Target, Options(), negGrid, 8192, Ground);
        Assert.True(posPlan.Ok && negPlan.Ok);
        Assert.Equal(posPlan.Id, negPlan.Id);
    }
}
