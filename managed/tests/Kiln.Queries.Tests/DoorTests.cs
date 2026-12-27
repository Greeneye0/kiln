// SPDX-License-Identifier: MIT
// Doors on a line of sight (VoxelSightOptions.SeeDoors) and Doors.State, on the test kit's world with Kiln.Game's types
// (kiln.types by name): a closed door hides and is named, an open one does not, no door leaves the voxels' answer, a
// door Kiln cannot read is Unknown with its reason and never "visible", and the check stays cheap with many doors.
using System.Diagnostics;
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed class DoorTests : IDisposable
{
    // two entities 20 m apart along x, looked between at 1.5 m up (the default offsets): the line runs at y 11.5, z 0
    private static readonly WorldPosition Viewer = new(0, 10, 0), Target = new(20, 10, 0), OnTheLine = new(10, 10, 0);
    // the kit has no kiln.build: the tests give the voxel cell (metres)
    private const double TestCell = 1;
    private static readonly VoxelSightOptions SeeDoors = new() { SeeDoors = true };

    public void Dispose()
    {
        DoorSight.CellOverride = null;
        DoorSight.Invalidate();
        DoorReads.Reset();
    }

    private static KilnHarness Started(double? cell = TestCell)
    {
        DoorSight.CellOverride = () => cell;
        DoorSight.Invalidate();
        DoorReads.Reset();
        var kiln = new KilnHarness();
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Clear;
        kiln.Step(2);
        return kiln;
    }

    private static (EntityId Viewer, EntityId Target) Pair(KilnHarness kiln) =>
        (kiln.Entities.Create(Viewer), kiln.Entities.Create(Target));

    // ---- the game's components, written by field name through kiln.types ----

    private static byte[] Blank(KilnHarness kiln, string type) => kiln.Run(() => new byte[GameTypes.Find("keen::ecs::" + type)!.Size]);

    private static int At(KilnHarness kiln, string type, string field) => kiln.Run(() => GameTypes.Find("keen::ecs::" + type)!.Field(field)!.Value.Offset);

    private static byte[] Toggle(KilnHarness kiln, byte state)
    {
        var b = Blank(kiln, "ServerToggleState");
        b[At(kiln, "ServerToggleState", "state")] = state;
        return b;
    }

    // a water blocker box: low corner and size in cells, in the door's frame
    private static byte[] WaterBox(KilnHarness kiln, Vector3 corner, (uint X, uint Y, uint Z) size, bool isDoor = true)
    {
        var b = Blank(kiln, "BlockWater");
        int o = At(kiln, "BlockWater", "customColliderOffset"), s = At(kiln, "BlockWater", "customColliderSize");
        BitConverter.TryWriteBytes(b.AsSpan(o), corner.X);
        BitConverter.TryWriteBytes(b.AsSpan(o + 4), corner.Y);
        BitConverter.TryWriteBytes(b.AsSpan(o + 8), corner.Z);
        BitConverter.TryWriteBytes(b.AsSpan(s), size.X);
        BitConverter.TryWriteBytes(b.AsSpan(s + 4), size.Y);
        BitConverter.TryWriteBytes(b.AsSpan(s + 8), size.Z);
        b[At(kiln, "BlockWater", "isDoor")] = isDoor ? (byte)1 : (byte)0;
        return b;
    }

    private static byte[] PathGrid(KilnHarness kiln, string kind)
    {
        var b = Blank(kiln, "PathGridInteraction");
        b[At(kiln, "PathGridInteraction", "interactionObjectType")] = (byte)kiln.Run(() =>
            GameTypes.Find("keen::ecs::PathGridInteractionObjectType")!.EnumValues.Single(v => v.Name == kind).Value);
        return b;
    }

    // a swinging door 2 m wide, 3 m high, 1 m deep around its position, as the player's door carries its parts
    private static EntityId Door(KilnHarness kiln, WorldPosition at, byte? state, bool shaped = true)
    {
        var door = kiln.Entities.Create(at);
        kiln.Entities.SetBytes(door, "DirectionalInteraction", Blank(kiln, "DirectionalInteraction"));
        if (state is { } s) kiln.Entities.SetBytes(door, "ServerToggleState", Toggle(kiln, s));
        if (shaped) kiln.Entities.SetBytes(door, "BlockWater", WaterBox(kiln, new Vector3(-1, 0, -0.5f), (2, 3, 1)));
        return door;
    }

    private const byte Closed = 0, Open = 1;

    // ---- the brief's four: closed, open, no door, unreadable ----

    [Fact]
    public void A_closed_door_on_the_line_hides_the_target_and_names_the_door_without_a_ray()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, Closed);
        var rays = kiln.Queries.Rays.Count;
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, null, false, null), (sight.Ok, sight.Reason, sight.Visible, sight.Obstruction));
        Assert.NotNull(sight.Door);
        Assert.Equal((door, DoorOpenState.Closed, null, true, false), (sight.Door.Door, sight.Door.State, sight.Door.Reason, sight.Door.Ok, sight.Door.IsOpen));
        Assert.False(string.IsNullOrWhiteSpace(sight.Door.DisplayName));
        Assert.Equal(rays, kiln.Queries.Rays.Count);  // decided without the voxel ray: no ray budget spent
    }

    [Fact]
    public void An_open_door_on_the_line_does_not_hide()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, Open);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, null, true, null, null), (sight.Ok, sight.Reason, sight.Visible, sight.Obstruction, sight.Door));
        // the state is read at every question: closed now, hidden now (same step, same list of doors)
        kiln.Entities.SetBytes(door, "ServerToggleState", Toggle(kiln, Closed));
        var closed = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, false, door), (closed.Ok, closed.Visible, closed.Door?.Door));
    }

    [Fact]
    public void Without_a_door_the_answer_is_the_voxels()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var clear = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, null, true, null, null), (clear.Ok, clear.Reason, clear.Visible, clear.Obstruction, clear.Door));
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Hit(new WorldPosition(5, 11.5, 0));
        var wall = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, false, null), (wall.Ok, wall.Visible, wall.Door));
        Assert.Equal(new WorldPosition(5, 11.5, 0), wall.Obstruction?.Position);
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Refused("NotLoaded");
        var unknown = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((false, "NotLoaded", false, null), (unknown.Ok, unknown.Reason, unknown.Visible, unknown.Door));
    }

    [Theory]
    [InlineData(null, "NoToggleState")]   // a door without the game's toggle state
    [InlineData((byte)2, "StateUnreadable")]  // a toggle byte that is neither off nor on
    public void A_door_whose_state_cannot_be_read_is_unknown_never_clear(byte? state, string why)
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, state);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((false, "DoorStateUnknown", false, null), (sight.Ok, sight.Reason, sight.Visible, sight.Obstruction));
        Assert.Equal((door, DoorOpenState.Unknown, why, false, false), (sight.Door!.Door, sight.Door.State, sight.Door.Reason, sight.Door.Ok, sight.Door.IsOpen));
        Assert.False(string.IsNullOrWhiteSpace(sight.Door.DisplayName));
        // voxels in the way decide: hidden is known whatever the door is
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Hit(new WorldPosition(5, 11.5, 0));
        var wall = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, false, null), (wall.Ok, wall.Visible, wall.Door));
        var read = kiln.Run(() => Doors.State(door));
        Assert.Equal((DoorOpenState.Unknown, why), (read.State, read.Reason));
    }

    // ---- where a door counts ----

    [Fact]
    public void A_closed_door_beside_the_line_or_behind_the_target_does_not_hide()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        Door(kiln, new WorldPosition(10, 10, 4), Closed);   // 4 m to the side: its box reaches 0.5 m
        Door(kiln, new WorldPosition(25, 10, 0), Closed);   // beyond the target
        Door(kiln, new WorldPosition(10, 14, 0), Closed);   // above: its box starts 2.5 m over the line
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, true, null), (sight.Ok, sight.Visible, sight.Door));
    }

    [Fact]
    public void The_nearest_closed_door_is_named_and_a_door_looked_at_does_not_hide_itself()
    {
        using var kiln = Started();
        var (a, _) = Pair(kiln);
        var far = Door(kiln, new WorldPosition(15, 10, 0), Closed);
        var near = Door(kiln, new WorldPosition(6, 10, 0), Closed);
        var target = Door(kiln, Target, Closed);
        Assert.Equal(near, kiln.Run(() => Queries.VoxelLineOfSight(a, target, SeeDoors)).Door?.Door);
        Assert.NotEqual(far, near);
        var self = kiln.Run(() => Queries.VoxelLineOfSight(a, near, SeeDoors));
        Assert.Equal((true, true), (self.Ok, self.Visible));  // the door at 6 m is the target: only the line to it counts
        var reverse = kiln.Run(() => Queries.VoxelLineOfSight(near, a, SeeDoors));
        Assert.Equal((true, true), (reverse.Ok, reverse.Visible)); // the viewer may also be the door
    }

    [Fact]
    public void A_closed_door_without_a_shape_kiln_can_read_is_unknown_near_the_line_only()
    {
        using var kiln = Started(cell: null);  // no voxel cell: no door has a shape
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, Closed);
        var near = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((false, "DoorShapeUnknown", false), (near.Ok, near.Reason, near.Visible));
        Assert.Equal((door, DoorOpenState.Closed, true), (near.Door!.Door, near.Door.State, near.Door.Ok));
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Hit(new WorldPosition(5, 11.5, 0));
        var wall = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, false, null), (wall.Ok, wall.Visible, wall.Door));  // voxels in the way decide
    }

    [Fact]
    public void A_door_without_a_water_box_counts_only_within_reach_of_the_line_and_only_closed()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var unshaped = Door(kiln, OnTheLine, Closed, shaped: false);
        Assert.Equal("DoorShapeUnknown", kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Reason);
        kiln.Entities.SetPosition(unshaped, new WorldPosition(10, 10, DoorSight.UnknownShapeReach + 1));
        DoorSight.Invalidate();
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        kiln.Entities.SetBytes(unshaped, "ServerToggleState", Toggle(kiln, Open));
        kiln.Entities.SetPosition(unshaped, OnTheLine);
        DoorSight.Invalidate();
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);  // open: its shape does not matter
    }

    [Fact]
    public void Without_SeeDoors_the_answer_is_the_one_of_32_11()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        Door(kiln, OnTheLine, Closed);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b));
        Assert.Equal((true, null, true, null, null), (sight.Ok, sight.Reason, sight.Visible, sight.Obstruction, sight.Door));
        Assert.False(new VoxelSightOptions().SeeDoors);
    }

    [Fact]
    public void The_box_turns_with_the_door()
    {
        // a box 2 m along x and 0.2 m along z; a line along x at z 0.5 misses it until the door turns 90 degrees about y
        WorldPosition from = new(-5, 0, 0.5), to = new(5, 0, 0.5), origin = new(0, 0, 0);
        Assert.Null(DoorSight.SegmentBox(from, to, origin, Quaternion.Identity, (0, 0, 0), (1, 1, 0.1)));
        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var t = DoorSight.SegmentBox(from, to, origin, turned, (0, 0, 0), (1, 1, 0.1));
        Assert.NotNull(t);
        Assert.Equal(0.49, t!.Value, 3);
        // the centre is in the door's frame too: moved 3 m along its x, turned onto z
        Assert.Null(DoorSight.SegmentBox(new(-5, 0, 0), new(5, 0, 0), origin, turned, (3, 0, 0), (1, 1, 0.1)));
        Assert.NotNull(DoorSight.SegmentBox(new(-5, 0, -3), new(5, 0, -3), origin, turned, (3, 0, 0), (1, 1, 0.1)));
    }

    // ---- Doors.State ----

    [Theory]
    [InlineData("DirectionalInteraction")]
    [InlineData("BlockWater")]
    [InlineData("PathGridInteraction")]
    public void Each_door_kind_is_found_by_its_part(string part)
    {
        using var kiln = Started();
        var door = kiln.Entities.Create(OnTheLine);
        kiln.Entities.SetBytes(door, "ServerToggleState", Toggle(kiln, Open));
        Assert.Equal((DoorOpenState.Unknown, "NotADoor"), Read(kiln, door));
        kiln.Entities.SetBytes(door, part, part switch
        {
            "DirectionalInteraction" => Blank(kiln, part),
            "BlockWater" => WaterBox(kiln, new Vector3(0, 0, 0), (2, 3, 1)),
            _ => PathGrid(kiln, "Door"),
        });
        Assert.Equal((DoorOpenState.Open, null), Read(kiln, door));
        kiln.Entities.SetBytes(door, "ServerToggleState", Toggle(kiln, Closed));
        Assert.Equal((DoorOpenState.Closed, null), Read(kiln, door));
    }

    [Fact]
    public void A_water_blocker_or_a_path_mover_that_is_no_door_is_not_a_door()
    {
        using var kiln = Started();
        var wall = kiln.Entities.Create(OnTheLine);
        kiln.Entities.SetBytes(wall, "ServerToggleState", Toggle(kiln, Closed));
        kiln.Entities.SetBytes(wall, "BlockWater", WaterBox(kiln, new Vector3(-1, 0, -0.5f), (2, 3, 1), isDoor: false));
        var creature = kiln.Entities.Create(new WorldPosition(8, 10, 0));
        kiln.Entities.SetBytes(creature, "ServerToggleState", Toggle(kiln, Closed));
        kiln.Entities.SetBytes(creature, "PathGridInteraction", PathGrid(kiln, "MovingObject"));
        Assert.Equal((DoorOpenState.Unknown, "NotADoor"), Read(kiln, wall));
        Assert.Equal((DoorOpenState.Unknown, "NotADoor"), Read(kiln, creature));
        var (a, b) = Pair(kiln);
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
    }

    [Fact]
    public void A_gone_entity_is_unknown_and_every_answer_has_a_name()
    {
        using var kiln = Started();
        var door = Door(kiln, OnTheLine, Closed);
        var read = kiln.Run(() => Doors.State(door));
        Assert.False(string.IsNullOrWhiteSpace(read.DisplayName));
        Assert.Equal(DisplayNameSource.Derived, read.DisplayNameSource);
        kiln.Entities.Destroy(door);
        Assert.Equal((DoorOpenState.Unknown, "EntityGone"), Read(kiln, door));
        var none = kiln.Run(() => Doors.State(default));
        Assert.Equal((DoorOpenState.Unknown, "EntityGone", false), (none.State, none.Reason, none.Ok));
        Assert.False(string.IsNullOrWhiteSpace(none.DisplayName));
    }

    [Fact]
    public void A_door_of_a_known_template_has_its_templates_name()
    {
        using var kiln = Started();
        var template = kiln.Spawned.AddTemplate("Prop_Door_Test", TemplateKind.Prop, "Test Door");
        var spawned = kiln.Run(() => Spawn.Entity(template, OnTheLine));
        kiln.Step();
        var door = spawned.Result;
        kiln.Entities.SetBytes(door, "DirectionalInteraction", Blank(kiln, "DirectionalInteraction"));
        kiln.Entities.SetBytes(door, "ServerToggleState", Toggle(kiln, Closed));
        var read = kiln.Run(() => Doors.State(door));
        Assert.Equal(kiln.Run(() => Spawn.Inspect(door))!.DisplayName, read.DisplayName);
        Assert.Equal("Test Door", read.DisplayName);
    }

    private static (DoorOpenState, string?) Read(KilnHarness kiln, EntityId e)
    {
        var r = kiln.Run(() => Doors.State(e));
        return (r.State, r.Reason);
    }

    // ---- the contract ----

    [Fact]
    public void Doors_State_reads_on_the_server_tick_under_queries_doors()
    {
        var m = typeof(Doors).GetMethod(nameof(Doors.State))!;
        Assert.NotNull(m.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
        Assert.NotNull(m.GetCustomAttributes(typeof(ServerOnlyAttribute), false).SingleOrDefault());
        Assert.Equal(["queries.doors"], m.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false).Cast<RequiresCapabilityAttribute>().Select(a => a.Name));
        using var kiln = Started();
        Assert.Throws<InvalidOperationException>(() => Doors.State(new EntityId(1)));  // not on the tick thread
    }

    [Theory]
    [InlineData("kiln.world")]
    [InlineData("world.find")]
    public void The_doors_row_follows_kiln_world(string dependency)
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, Closed);
        Assert.True(kiln.Run(() => Capabilities.Is("queries.doors")));
        kiln.Run(() => Capabilities.Report(dependency, CapabilityState.Unavailable, CapabilityReason.Faulted, "lost"));
        try
        {
            Assert.Equal("queries.doors", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Doors.State(door))).Capability);
            if (dependency == "world.find")
            {
                Assert.Equal("queries.doors", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors))).Capability);
                Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b)).Ok);  // without doors, as before
            }
        }
        finally { kiln.Run(() => Capabilities.Report(dependency, CapabilityState.Available)); }
        Assert.Equal(DoorOpenState.Closed, kiln.Run(() => Doors.State(door)).State);
    }

    // ---- review regressions ----

    [Theory]
    [InlineData(0.1, 5.0, true)]
    [InlineData(-0.1, -5.0, true)]
    [InlineData(0.1, -5.0, false)]
    [InlineData(-0.1, 5.0, false)]
    public void Inside_the_water_box_only_crossing_the_door_plane_hides(double startZ, double endZ, bool visible)
    {
        using var kiln = Started();
        var a = kiln.Entities.Create(new WorldPosition(10, 10, startZ));
        var b = kiln.Entities.Create(new WorldPosition(10, 10, endZ));
        Door(kiln, OnTheLine, Closed);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((true, visible), (sight.Ok, sight.Visible));
        var reverse = kiln.Run(() => Queries.VoxelLineOfSight(b, a, SeeDoors));
        Assert.Equal((true, visible), (reverse.Ok, reverse.Visible));
    }

    [Fact]
    public void A_moved_door_blocks_at_its_live_position_even_outside_its_old_grid_cell()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, new WorldPosition(10, 10, 50), Closed);
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        kiln.Entities.SetPosition(door, OnTheLine);
        kiln.Step(); // game transforms are published once per step
        Assert.Equal(door, kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Door?.Door);
    }

    [Fact]
    public void A_changed_water_box_is_not_read_from_the_old_snapshot()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, new WorldPosition(10, 10, 4), Closed);
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        kiln.Entities.SetBytes(door, "BlockWater", WaterBox(kiln, new Vector3(-1, 0, -5), (2, 3, 10)));
        kiln.Step();
        Assert.Equal(door, kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Door?.Door);
    }

    [Fact]
    public void Entity_churn_keeps_sight_available_until_new_doors_join_the_next_snapshot()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        var door = Door(kiln, OnTheLine, Closed);
        var pending = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.True(pending.Ok && pending.Visible);
        kiln.Step(DoorSight.RefreshSteps - 1);
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        kiln.Step();
        Assert.Equal(door, kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Door?.Door);
    }

    [Fact]
    public void A_new_world_session_does_not_reuse_an_equal_count_membership_snapshot()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var old = kiln.Entities.Create();
        Assert.True(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        kiln.LeaveWorld();
        kiln.Entities.Destroy(old);
        var door = Door(kiln, OnTheLine, Closed);
        kiln.EnterWorld(); // same count and step, but a different server session
        Assert.Equal(door, kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Door?.Door);
    }

    [Fact]
    public void An_unreadable_transform_does_not_erase_an_indexed_closed_door()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, Closed);
        Assert.False(kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Visible);
        kiln.Entities.SetBytes(door, "CurrentTransform", new byte[1]);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.False(sight.Visible);
    }

    [Fact]
    public void A_lost_types_capability_is_not_bypassed_by_the_cached_layout()
    {
        using var kiln = Started();
        var door = Door(kiln, OnTheLine, Closed);
        Assert.True(kiln.Run(() => Doors.State(door)).Ok);
        kiln.Run(() => Capabilities.Report("kiln.types", CapabilityState.Unavailable, CapabilityReason.Faulted, "lost"));
        try
        {
            Assert.Equal("queries.doors", Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Doors.State(door))).Capability);
        }
        finally { kiln.Run(() => Capabilities.Report("kiln.types", CapabilityState.Available)); }
    }

    [Fact]
    public void A_large_world_does_not_refuse_door_discovery()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        for (var i = 0; i < 100_001; i++) kiln.Entities.Create();
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.True(sight.Ok);
        Assert.True(sight.Visible);
    }

    [Fact]
    public void More_than_4096_doors_are_indexed_without_a_discovery_deadline()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        for (var i = 0; i < 4097; i++) Door(kiln, OnTheLine, Open);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.True(sight.Ok);
        Assert.True(sight.Visible);
        Assert.Equal(4097, DoorSight.Count);
    }

    [Fact]
    public void An_invalid_rotation_is_an_unknown_shape_not_an_identity_rotation()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, new WorldPosition(10, 10, 1), Closed);
        var bytes = kiln.Run(() => World.ReadBytes(door, "CurrentTransform"))!;
        var rotation = kiln.Run(() =>
        {
            var transform = GameTypes.Find("keen::ecs::CurrentTransform")!.Field("transform")!.Value;
            var orientation = transform.Type.Resolved.Field("orientation")!.Value;
            return (Offset: transform.Offset + orientation.Offset, Size: orientation.Type.Size);
        });
        bytes.AsSpan(rotation.Offset, rotation.Size).Clear();
        kiln.Entities.SetBytes(door, "CurrentTransform", bytes);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((false, "DoorShapeUnknown", false), (sight.Ok, sight.Reason, sight.Visible));
    }

    [Theory]
    [InlineData(1e12)]
    [InlineData(1e6)]
    public void A_huge_voxel_cell_cannot_overflow_or_expand_the_grid_without_bound(double cell)
    {
        using var kiln = Started(cell);
        var (a, b) = Pair(kiln);
        Door(kiln, OnTheLine, Closed);
        var sight = kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors));
        Assert.Equal((false, "DoorIndexUnavailable", false), (sight.Ok, sight.Reason, sight.Visible));
    }

    [Theory]
    [InlineData(0.1, 5.0, true)]
    [InlineData(0.1, -5.0, false)]
    public void The_inside_endpoint_rule_uses_the_rotated_local_door_plane(double startX, double endX, bool visible)
    {
        WorldPosition origin = new(0, 0, 0);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var hit = DoorSight.SegmentBox(new(startX, 0, 0), new(endX, 0, 0), origin, rotation,
            (0, 0, 0), (1, 1.5, 0.25), planeWhenInside: true);
        Assert.Equal(visible, hit is null);
    }

    [Fact]
    public void Wrapping_the_query_stamp_does_not_skip_a_door_as_already_tested()
    {
        using var kiln = Started();
        var (a, b) = Pair(kiln);
        var door = Door(kiln, OnTheLine, Closed);
        var stamp = typeof(DoorSight).GetField("_stamp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var previous = stamp.GetValue(null);
        try
        {
            stamp.SetValue(null, -1); // the next unchecked increment wraps to an entry's initial stamp (zero)
            Assert.Equal(door, kiln.Run(() => Queries.VoxelLineOfSight(a, b, SeeDoors)).Door?.Door);
        }
        finally { stamp.SetValue(null, previous); }
    }

    // ---- cost ----

    [Fact]
    public void A_door_check_stays_cheap_with_many_doors()
    {
        using var kiln = Started();
        // 2,000 doors over a square kilometre (a large build), half of them open; 2,000 checks of 30 m lines
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
            Door(kiln, new WorldPosition(random.NextDouble() * 1000, 10, random.NextDouble() * 1000), (byte)(i % 2));
        var lines = Enumerable.Range(0, 2000).Select(_ =>
        {
            var from = new WorldPosition(random.NextDouble() * 970, 11.5, random.NextDouble() * 970);
            return (from, new WorldPosition(from.X + 21, 11.5, from.Z + 21));
        }).ToArray();
        var (build, check, blocked) = kiln.Run(() =>
        {
            var layout = DoorReads.Layout!;
            var watch = Stopwatch.StartNew();
            DoorSight.Invalidate();
            DoorSight.On(lines[0].Item1, lines[0].Item2, default, default, layout);
            var built = watch.Elapsed.TotalMilliseconds;
            var hidden = 0;
            watch.Restart();
            foreach (var (from, to) in lines)
                if (DoorSight.On(from, to, default, default, layout).Closed is not null) hidden++;
            return (built, watch.Elapsed.TotalMilliseconds * 1000 / lines.Length, hidden);
        });
        Assert.Equal(2000, kiln.Run(() => DoorSight.Count));
        Assert.InRange(blocked, 1, lines.Length - 1);
        // loose bounds for a slow runner (win1 measured 1.2 microseconds a check and 5.2 ms for the list, 12-02)
        Assert.True(check < 200, $"a door check took {check:F1} microseconds");
        Assert.True(build < 500, $"the list of doors took {build:F1} ms to build");
    }
}
