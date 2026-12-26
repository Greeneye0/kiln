// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Where a voxel ray met the first voxel surface: terrain or building voxels, nothing else.</summary>
/// <param name="Position">Where the segment meets the voxel.</param>
/// <param name="Distance">Metres from the ray's start to <paramref name="Position"/>.</param>
/// <param name="Material">The kind of surface there, as the game's hash of its name (dirt is 0x8f8dcf01). Not the cell's
/// material id: that is in <paramref name="Voxel"/>.</param>
/// <param name="Voxel">The raw packed voxel. Its low byte is the cell's material id, the number <c>WorldMaterial.CellId</c>
/// and <c>WorldTables.CellIdOf</c> give.</param>
public sealed record VoxelRayHit(WorldPosition Position, double Distance, uint Material, ushort Voxel);

/// <summary>A voxel ray's answer. <see cref="Ok"/> with a <see cref="Hit"/>: the first voxel surface. <see cref="Ok"/>
/// without: the whole segment was read and is clear. Not <see cref="Ok"/>: nothing is known, and <see cref="Reason"/> says
/// why: <c>NotLoaded</c> (load the area with <c>Build.Load</c> and ask in a later step), <c>OutOfGrid</c>,
/// <c>BudgetExceeded</c> (ask next step), <c>WorldNotReady</c>, <c>ReentrantQuery</c>, <c>InvalidHit</c>, <c>FrameBudget</c> (the
/// mod's frame-read budget of this step is spent and the server's operator made it strict: ask next step).</summary>
/// <param name="Ok">True when the segment was read: <paramref name="Hit"/> is the answer.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="Hit">The first voxel surface on the segment; null when it is clear, and when not <see cref="Ok"/>.</param>
public sealed record VoxelRayResult(bool Ok, string? Reason, VoxelRayHit? Hit) : IKilnResult;

/// <summary>Whether voxels stand between two entities. <see cref="Ok"/> and <see cref="Visible"/>: nothing does.
/// <see cref="Ok"/> and not visible: <see cref="Obstruction"/> is the first voxel surface in the way, or, with
/// <see cref="VoxelSightOptions.SeeDoors"/>, <see cref="Door"/> is a closed door in the way (then <see cref="Obstruction"/>
/// is null). Not <see cref="Ok"/>: nothing is known (<see cref="Reason"/>: a ray's reasons, <c>EntityGone</c>, or with
/// <see cref="VoxelSightOptions.SeeDoors"/> <c>DoorStateUnknown</c>, <c>DoorShapeUnknown</c>, or
/// <c>DoorIndexUnavailable</c> for incomplete discovery); <see cref="Visible"/> is false then, and that does not mean "hidden".</summary>
/// <param name="Ok">True when the line was read: <paramref name="Visible"/> is the answer.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="Visible">True when no voxel (and, with <see cref="VoxelSightOptions.SeeDoors"/>, no closed door) stands
/// between the two entities. False when one does, and false when not <see cref="Ok"/>.</param>
/// <param name="Obstruction">The first voxel surface in the way; null when <paramref name="Visible"/>, when a closed door
/// decided the answer, and when not <see cref="Ok"/>.</param>
public sealed record VoxelSightResult(bool Ok, string? Reason, bool Visible, VoxelRayHit? Obstruction) : IKilnResult
{
    /// <summary>With <see cref="VoxelSightOptions.SeeDoors"/>: the door that decided the answer. A closed (or closing) door
    /// in the way (<see cref="Ok"/>, not <see cref="Visible"/>, no <see cref="Obstruction"/>), or a door on the line whose
    /// state or shape Kiln could not read while the voxels were clear (not <see cref="Ok"/>, <see cref="Reason"/>
    /// <c>DoorStateUnknown</c> or <c>DoorShapeUnknown</c>). Null for <c>DoorIndexUnavailable</c> (no complete index), otherwise, and always without
    /// <see cref="VoxelSightOptions.SeeDoors"/>. Since 0.2.0-dev.32.12.</summary>
    public DoorStateResult? Door { get; init; }

    /// <summary>Metres from the line's start to what is in the way: the first voxel surface (<see cref="Obstruction"/>'s
    /// distance) or where the line crosses a closed door (<see cref="Door"/>). Set by
    /// <see cref="Queries.LineOfSightBetween(WorldPosition, WorldPosition, LineOfSight, byte)"/> when not
    /// <see cref="Visible"/>; null otherwise (the older questions leave it null, and their door answers have no distance).
    /// Since 0.2.0-dev.32.37.</summary>
    public double? BlockedAt { get; init; }
}

/// <summary>What of an entity an overlap question looks at. <see cref="Origin"/>: its position, one point; not its collider.</summary>
public enum EntityQueryGeometry
{
    /// <summary>The entity's position, one point.</summary>
    Origin,
}

/// <summary>The entities whose origin is inside the shape, nearest first (then by id). <see cref="Total"/> is how many
/// matched; <see cref="Truncated"/> says the list was cut at the <c>max</c> asked for.</summary>
/// <param name="Ok">True when the service answered.</param>
/// <param name="Reason">Why nothing is known; null when <see cref="Ok"/>.</param>
/// <param name="Entities">The matching entities, nearest first, at most the <c>max</c> asked for. Empty when not <see cref="Ok"/>.</param>
/// <param name="Total">How many entities matched in all.</param>
/// <param name="Truncated">True when more matched than <paramref name="Entities"/> holds.</param>
public sealed record EntityQueryResult(bool Ok, string? Reason, IReadOnlyList<EntityId> Entities, int Total, bool Truncated) : IKilnResult;

/// <summary>From where to where <see cref="Queries.VoxelLineOfSight"/> looks: offsets in metres along the world's axes
/// (Y up) added to each entity's position. The default, 1.5 m up, is a convention, not a creature's eye.</summary>
public sealed record VoxelSightOptions
{
    /// <summary>Metres added to the first entity's position for the ray's start. Default 1.5 m up.</summary>
    public WorldPosition FromOffset { get; init; } = new(0, 1.5, 0);
    /// <summary>Metres added to the second entity's position for the ray's end. Default 1.5 m up.</summary>
    public WorldPosition ToOffset { get; init; } = new(0, 1.5, 0);
    /// <summary>The realm both entities are in. 0: the overworld.</summary>
    public byte Realm { get; init; }

    /// <summary>Also see the game's doors, gates and hatches by their state: a closed (or closing) door on the line hides
    /// the other entity, an open (or opening) one does not. Needs <c>queries.doors</c>. A closed door answers without a
    /// voxel ray (no ray budget is used); a door on the line whose state or shape Kiln cannot read gives
    /// <c>DoorStateUnknown</c> or <c>DoorShapeUnknown</c> when the voxels are clear. An incomplete discovery gives
    /// <c>DoorIndexUnavailable</c>. None of these means "visible"
    /// (docs/kiln/services/queries.md#doors). Default false: the answer of 0.2.0-dev.32.11, voxels only, so callers written
    /// before it keep it. Set it in new code. Since 0.2.0-dev.32.12.</summary>
    public bool SeeDoors { get; init; }
}
