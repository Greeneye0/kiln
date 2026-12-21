// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A transient ground body owned by the mod that created it.</summary>
public sealed class GroundMover
{
    internal GroundMover(string displayName, ControlLeaseSnapshot initial)
    {
        DisplayName = displayName;
        Initial = initial;
    }

    /// <summary>The name set by the mod that created this mover, without surrounding white space.</summary>
    public string DisplayName { get; }

    /// <summary>The admission snapshot. Observe <see cref="Lease"/> for a current transition.</summary>
    public ControlLeaseSnapshot Initial { get; }

    /// <summary>The body's world, generation and entity.</summary>
    public ControlBodyKey Body => Initial.Body;

    /// <summary>The owned lease, usable for ground input once it becomes active.</summary>
    public ControlLeaseId Lease => Initial.Lease;

    /// <summary>Revokes the mover's lease immediately and requests retirement at the next safe server step.</summary>
    /// <returns>True when retirement was accepted. If the mover is gone, stale or owned by another mod, returns false. A late
    /// call (code of the mod after it unloaded: from a thread, a timer or an await) asks nothing and returns false: the
    /// unload already retired the mod's movers (since 1.0).</returns>
    [ServerOnly, TickThreadOnly]
    [RequiresCapability("kiln.creature_control")]
    public bool Retire() => CreatureControl.RetireGroundMover(Body);
}

/// <summary>The admission of a permanent no-AI ground mover, or its refusal.</summary>
/// <param name="Mover">The owned mover when admitted. Its lease can still be pending.</param>
/// <param name="Reason">The reason for a refusal.</param>
public sealed record GroundMoverResult(GroundMover? Mover, string? Reason) : IKilnResult
{
    /// <summary>True when the owned mover was admitted.</summary>
    public bool Ok => Mover is not null;
}

public static unsafe partial class CreatureControl
{
    /// <summary>Creates a transient mover from a mod body template and requests its permanent ground lease.</summary>
    /// <remarks>The body must have compatible ground locomotion. Wait for its lease to become active before driving
    /// it. Its AI is then permanently absent. Retire it through <see cref="GroundMover.Retire"/> when finished.
    /// The caller picks a suitable loaded position in the server world. A late call (code of the mod after it unloaded: from
    /// a thread, a timer or an await) spawns nothing: no mover, "the mod owner was retired" (since 1.0).</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Ground)]
    public static GroundMoverResult SpawnGroundMover(Guid template, string displayName, WorldPosition position, float yawDegrees = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (template == Guid.Empty || !double.IsFinite(position.X) || !double.IsFinite(position.Y) ||
            !double.IsFinite(position.Z) || !float.IsFinite(yawDegrees))
            throw new ArgumentException("the mover needs a template and a finite position and yaw");
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) spawns nothing, before the tick check
        if (!ModContext.TryCallerOrRetired("CreatureControl.SpawnGroundMover", out var mod)) return new(null, LateReason);
        Services.RequireTickThread("CreatureControl.SpawnGroundMover");
        if (ModContext.LateCall("CreatureControl.SpawnGroundMover", mod)) return new(null, LateReason);  // the unloading instance's own call

        var table = MoverTable();
        if (table == null || table->SpawnMover == null || table->RetireMover == null ||
            table->Ground.DriveGround == null || table->Ground.Base.QueryControl == null)
            return new(null, "ground movers are unavailable");
        var request = new CreatureControlNative.MoverSpawnCommand
        {
            Size = (uint)sizeof(CreatureControlNative.MoverSpawnCommand),
            Template = template,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            YawDegrees = yawDegrees,
        };
        CreatureControlNative.State state = default;
        state.Size = (uint)sizeof(CreatureControlNative.State);
        // the mod's unload cancels its waits: subscribed before anything is asked (refused when it went meanwhile)
        if (mod is not null) lock (Gate) if (!WatchRetirement(mod)) return new(null, LateReason);
        var owner = OwnerOf(mod);
        var code = table->SpawnMover(owner, &request, &state);
        switch (code)
        {
            case CreatureControlNative.Unavailable:
                return new(null, "ground mover admission is unavailable in this world");
            case CreatureControlNative.NotFound:
                return new(null, "the mover template is unavailable");
            case CreatureControlNative.BufferTooSmall:
                return new(null, "the broker cannot track another mover");
            case CreatureControlNative.Revoked:
                return new(null, "the mod owner was retired");
            case CreatureControlNative.Internal:
                return new(null, "the game refused to spawn the mover");
        }
        Check(code, "CreatureControl.SpawnGroundMover");
        var snapshot = Convert(in state);
        if (state.Lease == 0) return new(null, snapshot.Reason);
        Track(state.Lease, owner, state.Body, mod, mine: false, snapshot);
        return new(new GroundMover(displayName.Trim(), snapshot), null);
    }

    internal static bool RetireGroundMover(ControlBodyKey body)
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) retires nothing, before the tick check
        if (!ModContext.TryCallerOrRetired("GroundMover.Retire", out var mod)) return false;
        Services.RequireTickThread("GroundMover.Retire");
        if (ModContext.LateCall("GroundMover.Retire", mod)) return false;  // the unloading instance's own call: its unload retires its movers
        var table = MoverTable();
        if (table == null || table->RetireMover == null) return false;
        var key = new CreatureControlNative.BodyKey
        {
            WorldEpoch = body.WorldEpoch,
            BodyGeneration = body.BodyGeneration,
            Entity = body.Entity.Value,
        };
        var code = table->RetireMover(OwnerOf(mod), key);
        if (code is CreatureControlNative.NotFound or CreatureControlNative.Unavailable) return false;
        Check(code, "GroundMover.Retire");
        return true;
    }

    private static CreatureControlNative.MoverTable* MoverTable()
    {
        var table = CreatureControlNative.T;
        return table == null || table->Header.Size < (uint)sizeof(CreatureControlNative.MoverTable)
            ? null : (CreatureControlNative.MoverTable*)table;
    }
}
