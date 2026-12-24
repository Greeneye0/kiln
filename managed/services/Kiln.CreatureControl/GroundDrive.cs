// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

/// <summary>The creature's configured ground gait.</summary>
public enum GroundGait
{
    /// <summary>Use the body's walk speed.</summary>
    Walk = 0,
    /// <summary>Use the body's run speed.</summary>
    Run = 1,
    /// <summary>Use the body's sprint speed.</summary>
    Sprint = 2,
}

/// <summary>A command for one ground-drive update.</summary>
/// <param name="Move">Horizontal direction and intensity in world X/Z, clamped to unit length.</param>
/// <param name="Look">Horizontal facing in world X/Z. Zero preserves the previous facing request.</param>
/// <param name="Gait">Selects the body's configured gait while moving.</param>
/// <param name="Jump">Requests one jump on a supported body and build.</param>
public readonly record struct GroundDriveCommand(Vector2 Move, Vector2 Look, GroundGait Gait, bool Jump = false)
{
    /// <summary>The point the body turns about, in metres ahead of its feet (the place of its transform, its middle seen from
    /// above): negative is behind it, 0 (the default) the feet themselves, as the game turns every body. Tested within -16 to 16 m
    /// (values beyond warn once and still run), the
    /// Z of <c>FlightVelocity.Pivot</c>. A horse that turns on the spot about its hind legs has its pivot at about -0.8.</summary>
    /// <remarks>Kiln moves the body with each part of the turn so that this point stays where it is. A wall stops that move
    /// like any other. It doesn't count as walking, neither for the body's animations nor for the other players. The metres
    /// are the world's and don't grow with the body's scale. The pivot holds for this one command, at any speed: give it with
    /// every command of the turn. Since 0.2.0-dev.33.28.</remarks>
    public float Pivot { get; init; }
}

/// <summary>The result of submitting a ground drive command.</summary>
public enum GroundDriveResult
{
    /// <summary>The command was queued. Writes will recheck authority in the native world program.</summary>
    Queued = 0,
    /// <summary>The ground drive program is unavailable. See <c>creature_control.ground</c>.</summary>
    Unavailable = 1,
    /// <summary>The snapshot is stale, belongs to another owner, or does not hold input authority.</summary>
    NoAuthority = 2,
    /// <summary>The current body cannot be driven on the ground.</summary>
    UnsupportedBody = 3,
    /// <summary>This build or body has no qualified ground jump path.</summary>
    JumpUnavailable = 4,
    /// <summary>The command has a <see cref="GroundDriveCommand.Pivot"/>, and Kiln can't turn a body about one on this build
    /// or in this world. Nothing was queued: send it again without the pivot. Since 0.2.0-dev.33.28.</summary>
    PivotUnavailable = 5,
}

public static unsafe partial class CreatureControl
{
    /// <summary>Queues one world update of ground input under the caller's exact winning lease transition.</summary>
    /// <remarks>Read a current snapshot after a lease becomes active. The most recent accepted command for the
    /// body wins. With no refresh, the next update neutralizes movement while that transition still owns input.
    /// Game locomotion can first consume the new input in the following step. A late call (code of the mod after it
    /// unloaded: from a thread, a timer or an await) queues nothing and answers <see cref="GroundDriveResult.NoAuthority"/>
    /// (since 1.0).</remarks>
    /// <exception cref="ArgumentException">A direction or the pivot is non-finite, or the gait is invalid.</exception>
    /// <exception cref="InvalidOperationException">Not on the server tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Ground)]
    public static GroundDriveResult DriveGround(ControlLeaseSnapshot authority, GroundDriveCommand command)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (!float.IsFinite(command.Move.X) || !float.IsFinite(command.Move.Y) ||
            !float.IsFinite(command.Look.X) || !float.IsFinite(command.Look.Y) || !Enum.IsDefined(command.Gait))
            throw new ArgumentException("ground direction must be finite and the gait must be defined", nameof(command));
        if (!float.IsFinite(command.Pivot))
            throw new ArgumentException("the pivot of a ground command must be finite", nameof(command));
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) drives nothing, before the tick check
        if (!ModContext.TryCallerOrRetired("CreatureControl.DriveGround", out var mod)) return GroundDriveResult.NoAuthority;
        Services.RequireTickThread("CreatureControl.DriveGround");
        if (ModContext.LateCall("CreatureControl.DriveGround", mod)) return GroundDriveResult.NoAuthority;  // the unloading instance's own call
        if (MathF.Abs(command.Pivot) > 16f)
            SoftLimits.WarnOnce("CreatureControl.DriveGround.Pivot",
                () => $"CreatureControl.DriveGround: pivot {command.Pivot:G} m is outside the tested -16..16 m range; a far pivot can sweep the body rapidly across the world or into geometry",
                mod);

        var table = CreatureControlNative.T;
        if (table == null || table->Header.Size < (uint)sizeof(CreatureControlNative.GroundTable))
            return GroundDriveResult.Unavailable;
        var ground = (CreatureControlNative.GroundTable*)table;
        if (ground->DriveGround == null) return GroundDriveResult.Unavailable;
        var request = new CreatureControlNative.GroundCommand
        {
            Size = (uint)sizeof(CreatureControlNative.GroundCommand),
            Body = new CreatureControlNative.BodyKey
            {
                WorldEpoch = authority.Body.WorldEpoch,
                BodyGeneration = authority.Body.BodyGeneration,
                Entity = authority.Body.Entity.Value,
            },
            Lease = authority.Lease.Value,
            TransitionSequence = authority.TransitionSequence,
            Gait = (uint)command.Gait,
            MoveX = command.Move.X,
            MoveZ = command.Move.Y,
            LookX = command.Look.X,
            LookZ = command.Look.Y,
            Jump = command.Jump ? 1u : 0u,
            Pivot = command.Pivot,
        };
        uint result;
        var rc = ground->DriveGround(OwnerOf(mod), &request, &result);
        Check(rc, "CreatureControl.DriveGround");
        return (GroundDriveResult)result;
    }
}
