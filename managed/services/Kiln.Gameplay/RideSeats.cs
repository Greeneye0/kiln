// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Numerics;

namespace Kiln;

/// <summary>Boards, drives and exits a server-world seat while holding the winning creature lease.</summary>
[ServerOnly]
[TickThreadOnly]
public static class RideSeats
{
    private static readonly RideSeatCoordinator Seats = new();
    private static readonly Dictionary<ModContext, Func<string?>> Owners = [];
    private static IDisposable? _tick;

    /// <summary>Reserves the seat and starts boarding. Poll <see cref="Inspect"/> until the result is active or ended.
    /// Use from an offer's callback with the player it identifies.</summary>
    public static RideSnapshot Board(RideSeat seat, EntityId player)
    {
        var owner = Caller();
        if (seat.Body.Id.Value is < 1024 or > 0x7fffffff || seat.Body.World == 0 || !player.IsPlayer ||
            !float.IsFinite(seat.BoardingRange) || seat.BoardingRange is <= 0 or > 32)
            return new(default, player, owner.Info.Id, RideStatus.Refused, RideReason.InvalidSeat);
        var frame = ValidateFrame(seat);
        if (frame != RideReason.None)
            return new(default, player, owner.Info.Id, RideStatus.Refused, frame);
        if (PlayerStates.InputSessionOf(player) is not { } input ||
            Attachments.Capture(EntityRef.Of(player)) is not { } rider || rider.World != seat.Body.World)
            return new(default, player, owner.Info.Id, RideStatus.Refused, RideReason.Stale);

        var result = Seats.Board(new LiveRide(owner, seat, rider, input));
        if (result.Status is RideStatus.Boarding or RideStatus.Active)
        {
            if (!Owners.ContainsKey(owner))
            {
                string? OnUnload()
                {
                    Seats.EndOwner(owner.Owner, LogFailure);
                    ForgetOwner(owner);
                    return null;
                }
                Owners.Add(owner, OnUnload);
                owner.UnloadStarting += OnUnload;
            }
            _tick ??= ServiceTick.Add("kiln rides", Pump);
        }
        return result;
    }

    internal static RideReason ValidateFrame(RideSeat seat)
    {
        if (seat.Target.Kind == AttachmentTarget.Root.Kind)
            return seat.InheritScale ? RideReason.None : RideReason.InvalidSeat;
        if (seat.Target.Kind != AttachmentTarget.Point(0).Kind || seat.Target.Slot >= 36 || seat.InheritScale)
            return RideReason.InvalidSeat;

        // A supported server point on a creature alone does not establish
        // a player rider's prediction, protection or recovery on that point.
        return RideReason.ProtectionUnavailable;
    }

    /// <summary>Reads a seat session owned by the calling mod.</summary>
    public static RideSnapshot Inspect(RideSessionId id) => Seats.Inspect(id, Caller().Owner);

    /// <summary>Requests a voluntary exit. If protection cannot prepare a destination, the rider may stay attached.</summary>
    public static RideSnapshot End(RideSessionId id) => Seats.End(id, Caller().Owner);

    // The Blocks gait driver can follow the seat's own authority, without granting the lease to mod code.
    internal static (ControlLeaseId Lease, Func<bool> IsActive) GaitSource(RideSessionId id)
    {
        var owner = Caller();
        if (Seats.ActiveGaitLease(id, owner.Owner, TaskBackend.Current?.ServerSession ?? 0) is not { } lease)
            throw new InvalidOperationException("Starting gaits requires the calling mod's active ride in this server world.");
        return (lease, () => owner.Alive && !owner.Unloading &&
            Seats.ActiveGaitLease(id, owner.Owner, TaskBackend.Current?.ServerSession ?? 0) == lease);
    }

    private static ModContext Caller()
    {
        Services.RequireTickThread("RideSeats");
        return ModContext.CurrentMod is { Alive: true, Unloading: false, Owner: not 0 } owner
            ? owner : throw new InvalidOperationException("Seat sessions require a live Kiln mod.");
    }

    private static void Pump(in TickInfo tick)
    {
        Seats.Advance(tick.ClockDeltaTime.TotalSeconds, LogFailure);
        foreach (var owner in Owners.Keys.ToArray())
            if (!Seats.HasOwner(owner.Owner)) ForgetOwner(owner);
        if (!Seats.Idle) return;
        _tick?.Dispose();
        _tick = null;
    }

    private static void ForgetOwner(ModContext owner)
    {
        if (Owners.Remove(owner, out var callback)) owner.UnloadStarting -= callback;
    }

    private static void LogFailure(Exception e) =>
        Backend.Current.Log(0, LogLevel.Warn, $"kiln rides: {e.GetType().Name}: {e.Message}");

    internal static void RegisterOperatorCommand()
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            RegisterOperatorCommand(Seats);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln rides: operator command unavailable: {e.Message}");
        }
        finally { ModContext.CurrentMod = previous; }
    }

    internal static CommandRegistration RegisterOperatorCommand(RideSeatCoordinator seats) =>
        Commands.Register("rides", context => Operator(context, seats), CommandPermission.Admin,
            "list | end <id>", "List or end riding sessions.");

    private static void Operator(CommandContext context, RideSeatCoordinator seats)
    {
        if (context.Count == 1 && context.Args[0] == "list")
        {
            var rows = seats.List();
            if (rows.Length == 0) context.Reply("No seat sessions.");
            foreach (var row in rows)
                context.Reply($"{row.Id} {row.Status}, rider {row.Rider.Value}, mod {row.Owner}");
            return;
        }
        if (context.Count == 2 && context.Args[0] == "end" && Parse(context.Args[1], out var id))
        {
            var ended = seats.End(id, 0, forced: true);
            context.Reply(ended.Status == RideStatus.Refused ? "That seat session has expired." : $"{id} {ended.Status}.");
            return;
        }
        throw new CommandException("Use rides list or rides end <world/body/generation/sequence>.");
    }

    internal static bool Parse(string value, out RideSessionId id)
    {
        id = default;
        var parts = value.Split('/');
        if (parts.Length != 4 ||
            !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var world) || world == 0 ||
            !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var body) || body == 0 ||
            !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var generation) ||
            !ulong.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || sequence == 0)
            return false;
        id = new(world, new EntityId(body), generation, sequence);
        return true;
    }

    private sealed class LiveRide(ModContext owner, RideSeat seat, AttachmentEntity rider, PlayerInputSession input)
        : IRideBinding
    {
        private const PlayerActions RequiredActions = PlayerActions.Movement | PlayerActions.Glider;
        private ControlLeaseId _lease;
        private Vector2 _forward = Vector2.UnitY;
        private ulong _lastSample;

        public RideCandidate Candidate { get; } = new(seat.Body.World, seat.Body.Id, seat.Body.Key.Generation, rider.Id, owner.Owner,
            owner.Info.Id);
        public bool OwnerAlive => owner.Alive;
        public ControlLeaseId ControlLease => _lease;
        public bool SameRider(IRideBinding other) => other is LiveRide ride && ride.Input == Input && ride.Seat == Seat;
        private PlayerInputSession Input => input;
        private RideSeat Seat => seat;

        public RideReason Validate(bool checkRange)
        {
            if (!owner.Alive || owner.Unloading) return RideReason.OwnerUnloaded;
            if (PlayerStates.InputSessionOf(rider.Id) != input ||
                AsOwner(() => Attachments.Capture(EntityRef.Of(rider.Id))) is not { } liveRider || !liveRider.Equals(rider))
                return RideReason.Disconnected;
            if (AsOwner(() => Attachments.Capture(EntityRef.Of(seat.Body.Id))) is not { } body || !body.Equals(seat.Body))
                return RideReason.Stale;
            if (!Eligible()) return RideReason.Ineligible;
            if (!Attachments.RootAvailable || !Attachments.CanForceEnd || !Capabilities.Is("creature_control.ground") ||
                (PlayerStates.InputFields & (PlayerInputFields.Move | PlayerInputFields.Look)) !=
                (PlayerInputFields.Move | PlayerInputFields.Look))
                return RideReason.Unavailable;
            if (!checkRange) return RideReason.None;
            if (World.Position(rider.Id) is not { } a || World.Position(body.Id) is not { } b ||
                !(a.DistanceTo(b) <= seat.BoardingRange)) return RideReason.OutOfRange;
            return RideReason.None;
        }

        private bool Eligible()
        {
            if (Client.State == ClientState.Hosting && Client.LocalPlayer == rider.Id) return true;
            if (Network.PeerOf(rider.Id) is { State: NetPeerState.Ready } peer && peer.Id == input.Peer &&
                peer.Mods.Any(m => m.Id == owner.Info.Id && m.Version == owner.Info.Version)) return true;
            // A synthetic player exists only in a dedicated lab. It has no game client or manifest.
            return IsLabRider(input);
        }

#pragma warning disable KILNX001
        private static bool IsLabRider(PlayerInputSession session) =>
            LabBots.Status().Available && LabBots.All().Any(b => b.InGame && b.Entity == session.Entity &&
                b.Machine == session.Peer && b.Connection == session.Connection);
#pragma warning restore KILNX001

        public IDisposable? Lease()
        {
            var request = AsOwner(() => CreatureControl.Acquire(EntityRef.Of(seat.Body.Id), ControlRole.Ridden,
                CreatureControl.NewRequestId()));
            if (!request.Ok) return null;
            _lease = request.Lease;
            return new LeaseRelease(this);
        }

        public RideAuthority Authority => CreatureControl.Inspect(_lease) switch
        {
            { CanDrive: true } => RideAuthority.Ready,
            { IsTerminal: false } => RideAuthority.Waiting,
            _ => RideAuthority.Lost,
        };

        public IRideActionHold? HoldActions()
        {
            if (Players.Find(rider.Id) is not { InGame: true } player ||
                (player.GetActionHoldAvailability(RequiredActions).Available & RequiredActions) != RequiredActions) return null;
            return new ActionBinding(AsOwner(() => player.HoldActions(RequiredActions)));
        }

        public IRideAttachment? Attach(out RideReason reason)
        {
            var start = AsOwner(() => Attachments.Attach(new(seat.Body, rider, seat.Target, seat.Offset, seat.InheritScale)));
            reason = start.Snapshot.Reason == AttachmentReason.GuardUnavailable ? RideReason.ProtectionUnavailable : RideReason.AttachmentRefused;
            return start.Handle is { } handle ? new AttachmentBinding(this, handle) : null;
        }

        public RideReason Drive()
        {
            if (CreatureControl.Inspect(_lease) is not { CanDrive: true } authority) return RideReason.AuthorityLost;
            var sample = PlayerStates.InputOf(input);
            var command = default(GroundDriveCommand);
            if (sample.Status == PlayerInputStatus.Fresh &&
                (sample.Fields & (PlayerInputFields.Move | PlayerInputFields.Look)) == (PlayerInputFields.Move | PlayerInputFields.Look))
            {
                var look = new Vector2(sample.Look.X, sample.Look.Z);
                if (look.LengthSquared() > 1e-6f) _forward = Vector2.Normalize(look);
                var right = new Vector2(_forward.Y, -_forward.X);
                var gait = (sample.Held & PlayerInputButtons.Sprint) != 0 ? GroundGait.Sprint :
                    sample.Move.LengthSquared() >= 0.36f ? GroundGait.Run : GroundGait.Walk;
                var jump = sample.SampleStep != _lastSample && (sample.Pressed & PlayerInputButtons.Jump) != 0;
                _lastSample = sample.SampleStep;
                command = new GroundDriveCommand(right * sample.Move.X + _forward * sample.Move.Y, _forward, gait, jump);
            }
            var result = AsOwner(() => CreatureControl.DriveGround(authority, command));
            if (result == GroundDriveResult.JumpUnavailable && command.Jump)
                result = AsOwner(() => CreatureControl.DriveGround(authority, command with { Jump = false }));
            return result switch
            {
                GroundDriveResult.Queued => RideReason.None,
                GroundDriveResult.NoAuthority => RideReason.AuthorityLost,
                _ => RideReason.Unavailable,
            };
        }

        private T AsOwner<T>(Func<T> operation)
        {
            var previous = ModContext.CurrentMod;
            ModContext.CurrentMod = owner;
            try { return operation(); }
            finally { ModContext.CurrentMod = previous; }
        }

        private sealed class LeaseRelease(LiveRide ride) : IDisposable
        {
            public void Dispose()
            {
                if (ride.OwnerAlive) _ = ride.AsOwner(() => CreatureControl.Release(ride._lease));
            }
        }

        private sealed class AttachmentBinding(LiveRide ride, AttachmentHandle handle) : IRideAttachment
        {
            public AttachmentSnapshot Current => Attachments.ExactReceipt(handle);

            public AttachmentReason End(bool forced) => ride.AsOwner(() => forced ? handle.ForceEnd() : handle.End()).Reason;
        }

        private sealed class ActionBinding(PlayerActionHold hold) : IRideActionHold
        {
            public bool IsInstalled => hold.IsInstalled;
            public void Dispose() => hold.Dispose();
        }
    }
}
