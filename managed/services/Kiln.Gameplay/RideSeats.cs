// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Numerics;

namespace Kiln;

/// <summary>Boards, drives and exits a server-world seat while holding the winning creature lease.</summary>
[ServerOnly]
[TickThreadOnly]
public static class RideSeats
{
    private static readonly RiderSizes Sizes = new(SizeOf, WriteSize, line => Backend.Current.Log(0, LogLevel.Info, line));
    private static readonly RideSeatCoordinator Seats = new(
        line => Backend.Current.Log(0, LogLevel.Info, line),
        RiderViews.Tell, RiderViews.Tell, RiderViews.Tell, Sizes, RiderViews.Tell,
        line => Backend.Current.Log(0, LogLevel.Warn, line));
    private static readonly Dictionary<ModContext, Func<string?>> Owners = [];
    private static IDisposable? _tick;
    private static int _tickGeneration = -1;

    // A mod that sets a rider's size during a ride means the size they have after it.
    static RideSeats() => TransformScale.Asked += static (entity, scale) => Seats.Resized(entity, new(scale.X, scale.Y, scale.Z));

    /// <summary>Where an admitted rider comes from: a real player (the game's own in-game record) or a kiln.labbot bot
    /// (lab only). kiln.world's admission (attachments.player) decides; this side mirrors it to refuse early.</summary>
    internal enum RiderSource { None = 0, Player = 1, Lab = 2 }

    /// <summary>The exact rider a seat admitted: a later check must find the same source and the same identity. A
    /// player's Id and InGameStep are 0; a lab bot's Id is its kiln.labbot id.</summary>
    internal readonly record struct AdmittedRiderIdentity(
        RiderSource Source, int Id, int Slot, uint Connection, uint Machine, ulong JoinedStep, ulong InGameStep);

    /// <summary>kiln.world's row: a new mortal rider can be admitted now (fall protection, recovery and the stock teleport
    /// guard are up, and a rider source is open: player carry, on by default, or a marked lab).</summary>
    internal const string PlayerCarryCapability = "attachments.player";

    /// <summary>kiln.creature_control's rows: players can fly on a creature, and a controlled landing.</summary>
    internal const string FlightRiddenCapability = "creature_control.flight.ridden";
    internal const string LandingCapability = "creature_control.flight.landing";

    /// <summary>Reserves the seat and starts boarding. Poll <see cref="Inspect"/> until the result is active or ended.
    /// Use from an offer's callback with the player it identifies. A late call (code of a mod that already unloaded: its own
    /// thread, a timer or an await that resumed after it) boards nothing and answers Refused with
    /// <see cref="RideReason.OwnerUnloaded"/>.</summary>
    public static RideSnapshot Board(RideSeat seat, EntityId player)
    {
        if (LiveCaller("RideSeats.Board", out var gone) is not { } owner) return Late(gone, player);
        if (seat.Body.Id.Value is < 1024 or > 0x7fffffff || seat.Body.World == 0 || !player.IsPlayer ||
            !float.IsFinite(seat.BoardingRange) || seat.BoardingRange <= 0 || !ValidateOffset(seat.Offset) ||
            seat.EaseIn is { Valid: false } || seat.Drive is not (RideDrive.Seat or RideDrive.Mod))
            return new(default, player, owner.Info.Id, RideStatus.Refused, RideReason.InvalidSeat);
        if (seat.BoardingRange > 32f)
            SoftLimits.WarnOnce("RideSeats.BoardingRange",
                () => $"RideSeats.Board: BoardingRange {seat.BoardingRange:G} m exceeds the tested 32 m range; boarding from farther away may reach unloaded bodies or unexpected distances",
                owner);
        WarnFarOffset(seat.Offset, "RideSeats.Board", owner);
        if (seat.Slot is { Rest: { } rest } && ValidateOffset(rest))
            WarnFarOffset(rest, "RideSeats.Board.Slot", owner);
        var frame = ValidateFrame(seat);
        var flight = ValidateFlight(seat.Flight);
        if (frame == RideReason.InvalidSeat || flight == RideReason.InvalidSeat)
            return new(default, player, owner.Info.Id, RideStatus.Refused, RideReason.InvalidSeat);
        // No rider can be admitted now (player carry off on this server, fall protection or recovery missing, the
        // teleport guard still installing, or a held fault): refuse before any capture, lease or seat work.
        if (!Capabilities.Is(PlayerCarryCapability) ||
            (seat.Flight is not null && !Capabilities.Is(FlightRiddenCapability)))  // player flight off
            return new(default, player, owner.Info.Id, RideStatus.Refused, RideReason.ProtectionUnavailable);
        var session = PlayerStates.InputSessionOf(player);
        AdmittedRiderIdentity? admitted = session is { } candidate && TryResolveAdmittedRider(candidate, out var resolved)
            ? resolved : null;
        var source = admitted?.Source ?? RiderSource.None;
        if (frame == RideReason.ProtectionUnavailable) frame = ValidateFrame(seat, source);
        if (flight == RideReason.ProtectionUnavailable) flight = ValidateFlight(seat.Flight, source);
        if (frame != RideReason.None)
            return new(default, player, owner.Info.Id, RideStatus.Refused, frame);
        if (flight != RideReason.None)
            return new(default, player, owner.Info.Id, RideStatus.Refused, flight);
        if (session is not { } input || input.Native.WorldSession != seat.Body.World || input.Entity != player ||
            Attachments.Capture(EntityRef.Of(player)) is not { } rider || rider.World != seat.Body.World ||
            rider.Key.PlayerSession != ExpectedPlayerStamp(input))
            return new(default, player, owner.Info.Id, RideStatus.Refused, RideReason.Stale);

        var result = Seats.Board(new LiveRide(owner, seat, rider, input, admitted));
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
            if (_tick is null || _tickGeneration != ServiceTick.Generation)
            {
                _tickGeneration = ServiceTick.Generation;
                _tick = ServiceTick.Add("kiln rides", Pump);
            }
        }
        return result;
    }

    internal static RideReason ValidateFrame(RideSeat seat, RiderSource rider = RiderSource.None)
    {
        if (seat.Target.Kind == AttachmentTarget.Root.Kind)
            return seat.InheritScale ? RideReason.None : RideReason.InvalidSeat;
        if (seat.Target.Kind != AttachmentTarget.Point(0).Kind || seat.Target.Slot >= 36 || seat.InheritScale || seat.Slot is not null)
            return RideReason.InvalidSeat;

        // An animated seat needs an admitted rider (a real player or a lab bot). The native provider separately admits
        // the exact rider, holds its fall protection and checks the live slot.
        return rider != RiderSource.None ? RideReason.None : RideReason.ProtectionUnavailable;
    }

    internal static RideReason ValidateFlight(RideFlight? flight, RiderSource rider = RiderSource.None)
    {
        if (flight is not { } f) return RideReason.None;
        switch (f.Mode)
        {
            case RideFlightMode.Hover:
                if (f.Momentum is not null) return RideReason.InvalidSeat;
                if (f.Profile is { } hoverProfile && !ValidFlightProfile(hoverProfile)) return RideReason.InvalidSeat;
                break;
            case RideFlightMode.Momentum:
                if ((f.Profile is null) != (f.Momentum is null)) return RideReason.InvalidSeat;
                if (f.Profile is { } momProfile && !ValidFlightProfile(momProfile)) return RideReason.InvalidSeat;
                if (f.Momentum is { } momentum && !ValidFlightMomentum(momentum)) return RideReason.InvalidSeat;
                break;
            default:
                return RideReason.InvalidSeat;
        }

        // A flying seat carries an admitted rider: a real player, or a lab bot.
        return rider != RiderSource.None ? RideReason.None : RideReason.ProtectionUnavailable;
    }

    // No limit of Kiln's: finite and above zero (the ceiling may be positive infinity, for none).
    private static bool ValidFlightProfile(FlightProfile profile) =>
        Positive(profile.HorizontalMetresPerSecond) && Positive(profile.ClimbMetresPerSecond) &&
        Positive(profile.AccelerationMetresPerSecondSquared) && profile.CeilingMetres > 0;

    private static bool ValidFlightMomentum(FlightMomentum momentum) =>
        Positive(momentum.DecelerationMetresPerSecondSquared) && Positive(momentum.TurnDegreesPerSecond);

    private static bool Positive(float value) => value > 0 && float.IsFinite(value);

    internal static ulong ExpectedPlayerStamp(PlayerInputSession session)
    {
        const ulong valueMark = 1UL << 59;
        const int stepBits = 34;
        const ulong stepMask = (1UL << stepBits) - 1;
        const ulong generationMask = (1UL << 25) - 1;
        var value = valueMark | ((((ulong)session.Connection >> 6) & generationMask) << stepBits) |
                    (session.Native.JoinedStep & stepMask);
        return IdentitySources.Stamp(EntitySourceOrder.Players, value);
    }

    // The admitted rider of a live input session, as kiln.world admits it (attachment_rider.h): a kiln.labbot bot that
    // matches exactly is a lab rider; a slot a live bot holds is never a player; otherwise the game's own in-game record
    // with this connection and join is a player rider. An outage of either roster refuses. kiln.world still decides
    // (its lab source also needs the lab marker; player carry can be off): this only refuses early and pins the identity.
#pragma warning disable KILNX001
    internal static bool TryResolveAdmittedRider(PlayerInputSession session, out AdmittedRiderIdentity identity)
    {
        identity = default;
        if (session.Native.WorldSession == 0 || !session.Entity.IsPlayer || session.Connection == 0 ||
            (session.Connection & 63u) != session.Entity.Value - 1)
            return false;
        var expectedSlot = checked((int)(session.Entity.Value - 1));
        if (Capabilities.Is(LabBots.Capability))
        {
            try
            {
                if (LabBots.Status().Available)
                {
                    var bots = LabBots.All();
                    foreach (var b in bots)
                    {
                        if (b.InGame && b.Id > 0 && b.Entity == session.Entity && b.Slot == expectedSlot &&
                            session.Peer != 0 && b.Machine == session.Peer && b.Connection == session.Connection &&
                            b.JoinedStep != 0 && b.InGameStep >= b.JoinedStep)
                        {
                            identity = new(RiderSource.Lab, b.Id, b.Slot, b.Connection, b.Machine, b.JoinedStep, b.InGameStep);
                            return true;
                        }
                    }
                    foreach (var b in bots)
                        if ((b.Entity == session.Entity || b.Slot == expectedSlot) &&
                            b.Phase is >= LabBotPhase.Connecting and <= LabBotPhase.Leaving)
                            return false;  // a live bot holds the slot: only that exact bot may ride there
                }
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
            {
                return false;
            }
        }
        try
        {
            if (Players.Find(session.Entity) is not { InGame: true } player || player.Slot != expectedSlot ||
                player.Handle != session.Connection || player.JoinedStep != session.Native.JoinedStep)
                return false;
            identity = new(RiderSource.Player, 0, player.Slot, player.Handle, session.Peer, player.JoinedStep, 0);
            return true;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool MatchesAdmittedRider(PlayerInputSession session, AdmittedRiderIdentity expected) =>
        TryResolveAdmittedRider(session, out var current) && current == expected;
#pragma warning restore KILNX001

    internal const float TestedOffsetMetres = 1_000_000f;
    // Signed 32.32 fixed-point world coordinate width (±2^31 m).
    internal const float MaxOffsetMetres = 2_147_483_648f;

    internal static bool ValidateOffset(AttachmentOffset offset)
    {
        var p = offset.Position;
        var q = offset.Orientation;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) ||
            MathF.Abs(p.X) >= MaxOffsetMetres || MathF.Abs(p.Y) >= MaxOffsetMetres || MathF.Abs(p.Z) >= MaxOffsetMetres ||
            !float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            return false;
        var norm = Math.Sqrt((double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W);
        return Math.Abs(norm - 1.0) <= 0.001;
    }

    internal static void WarnFarOffset(AttachmentOffset offset, string api, ModContext? mod = null, object? scope = null, Action<string>? sink = null)
    {
        var p = offset.Position;
        if (MathF.Abs(p.X) > TestedOffsetMetres || MathF.Abs(p.Y) > TestedOffsetMetres || MathF.Abs(p.Z) > TestedOffsetMetres)
            SayFarOffset(p, api, mod, scope, sink);
    }

    // On its own: a lambda in WarnFarOffset would cost an allocation in every Move of a rider, warning or not.
    private static void SayFarOffset(Vector3 p, string api, ModContext? mod, object? scope, Action<string>? sink) =>
        SoftLimits.WarnOnce($"{api}.Offset",
            () => $"{api}: offset ({p.X:G}, {p.Y:G}, {p.Z:G}) m exceeds the tested ±1,000,000 m range; far offsets may lose float32 precision or place the rider outside loaded areas",
            mod, scope, sink);

    /// <summary>Reads a seat session owned by the calling mod. Usable from the mod's <see cref="Mod.OnUnload"/>, after Kiln
    /// ended the mod's rides when its unload began. A late call (code of a mod that already unloaded: its own thread, a timer
    /// or an await that resumed after it) reads nothing and answers Refused with <see cref="RideReason.OwnerUnloaded"/>.</summary>
    public static RideSnapshot Inspect(RideSessionId id) =>
        LiveCaller("RideSeats.Inspect", out var gone, cleanup: true) is { } owner ? Seats.Inspect(id, owner.Owner) : Late(gone, default);

    /// <summary>Requests a voluntary exit. Ground seats release the rider in place with fall protection for
    /// the drop. No landing site is required. An attachment watch can veto the request. In the air (since 0.2.0-dev.33.28)
    /// the creature lands first; where it can't, the answer is Active with a reason and the ride goes on (see <see cref="EndAs"/>).
    /// From the mod's <see cref="Mod.OnUnload"/> this reports the forced exit Kiln began when the unload started. A late call
    /// (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) ends nothing (Kiln
    /// ended the mod's rides when its unload began) and answers Refused with <see cref="RideReason.OwnerUnloaded"/>.</summary>
    public static RideSnapshot End(RideSessionId id) =>
        LiveCaller("RideSeats.End", out var gone, cleanup: true) is { } owner ? Seats.End(id, owner.Owner) : Late(gone, default);

    // ---- players fly on a creature (0.2.0-dev.33.28, experimental): the ride of the calling mod, on the server tick. A late call does
    // nothing and answers a refusal. ----

    /// <summary>Takes off with the ridden creature in Kiln's hover flight with the creature's own limits. While a landing
    /// runs, breaks it off and flies on; <see cref="FlightResult.NotReady"/> once the engine sets the creature down. In the
    /// air it changes nothing. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [RequiresCapability(FlightRiddenCapability)]
    public static FlightState TakeOff(RideSessionId ride) => TakeOffRide(ride, default);

    /// <summary>Takes off in a chosen way: from a stand or at a run, with a flight mode and limits. They hold until the
    /// creature is on the ground again; the next take-off may choose others. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [RequiresCapability(FlightRiddenCapability)]
    public static FlightState TakeOff(RideSessionId ride, FlightTakeOff takeOff) => TakeOffRide(ride, takeOff);

    /// <summary>Lands right below and rides on. The rider stays seated. The answer says why not; then the creature flies on
    /// under control. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>A landing that has begun can still be broken off, by a player who walks onto the place for example:
    /// <see cref="FlightPhaseChangedEvent"/> says so, with the reason.</remarks>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [RequiresCapability(LandingCapability)]
    public static LandingCheck Land(RideSessionId ride) => LandRide(ride, default);

    /// <summary>Lands at a chosen place, at a run, or right where the creature is (<see cref="LandingStyle.Drop"/>, without any
    /// check). The rider stays seated. Since 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    [RequiresCapability(LandingCapability)]
    public static LandingCheck Land(RideSessionId ride, FlightLanding landing) => LandRide(ride, landing);

    /// <summary>Reads the flight of a ride: phase, velocity, height, whether it can land here or take off here. Also valid on
    /// the ground. While the ride is still boarding nothing was read yet: <see cref="FlightReading.Result"/> is
    /// <see cref="FlightResult.NotReady"/>, as for a take-off then. Where players can't fly it is
    /// <see cref="FlightResult.Unavailable"/>, and <c>Capabilities.Why("creature_control.flight.ridden")</c> says why. Since
    /// 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static FlightReading ReadFlight(RideSessionId ride) =>
        LiveCaller("RideSeats.ReadFlight", out _, cleanup: true) is { } owner
            ? Seats.ReadFlight(ride, owner.Owner) : CreatureControl.NoAuthorityReading();

    /// <summary>Moves the rider's place on the creature. The newest place wins while an earlier one is on its way. Since
    /// 0.2.0-dev.33.28.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static RideMove Move(RideSessionId ride, AttachmentOffset to)
    {
        if (LiveCaller("RideSeats.Move", out _) is not { } owner) return new(RideMoveStatus.Refused, RideReason.OwnerUnloaded, default);
        if (ValidateOffset(to)) WarnFarOffset(to, "RideSeats.Move", owner);
        return Seats.Move(ride, owner.Owner, to);
    }

    /// <summary>Moves the rider's place on the creature in <paramref name="over"/>: straight from where they are, at an even
    /// pace. Players with this Kiln see every frame of it, not the server's steps. Since 0.2.0-dev.33.28.</summary>
    /// <remarks>
    /// <para>The newest call wins and goes on from where the rider is now. For a curve, call again before the last piece is
    /// over and aim that far ahead: every 0.1 seconds to the place 0.15 seconds from now. Waiting for
    /// <see cref="RideMoveStatus.There"/> between two pieces makes the rider stand still each time.</para>
    /// <para>On the server the rider follows the same line in steps, so range, hits and a fall go by the way too.
    /// <see cref="RideSnapshot.MovingTo"/> and <see cref="RideSnapshot.MoveLeft"/> tell what is left of it.
    /// <see cref="End"/> waits for the end of the way; <see cref="RideExit.SafeFall"/> and <see cref="RideExit.LetGo"/> don't.
    /// <see cref="Move(RideSessionId, AttachmentOffset)"/> breaks it off and puts the rider there at once, and so does a
    /// duration of zero.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="over"/> is negative.</exception>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static RideMove Move(RideSessionId ride, AttachmentOffset to, TimeSpan over)
    {
        if (LiveCaller("RideSeats.Move", out _) is not { } owner) return new(RideMoveStatus.Refused, RideReason.OwnerUnloaded, default);
        ArgumentOutOfRangeException.ThrowIfLessThan(over, TimeSpan.Zero);
        if (ValidateOffset(to)) WarnFarOffset(to, "RideSeats.Move", owner);
        return Seats.Move(ride, owner.Owner, to, over.TotalSeconds);
    }

    /// <summary>Lets the rider go with a slot of the creature's body, or with its root again (null). Players with this Kiln see
    /// the rider where the slot is in every frame: in a lean, a bow, a beat of the wings, on the ground and in the air. Since
    /// 0.2.0-dev.33.28.</summary>
    /// <remarks>
    /// <para>The rider's own place stays what it is: <see cref="RideSnapshot.Offset"/> and <c>RideSeats.Move</c> mean the
    /// creature at rest, and the slot's movement comes on top. On the server the rider follows the slot in steps, so range, hits
    /// and a fall go by it too; <see cref="RideSnapshot.Placed"/> says where they are.</para>
    /// <para>Without <see cref="RideSlot.Rest"/> the offset is one in the slot's own frame. Move the rider there in the same
    /// step, or use it from the start in <see cref="RideSeat.Slot"/>.</para>
    /// <para>The answer keeps the old slot and has a reason when the new one can't be used:
    /// <see cref="RideReason.InvalidSeat"/> for a name the game doesn't know, an unsound place or a seat on a point,
    /// <see cref="RideReason.Unavailable"/> for a slot this body hasn't.</para>
    /// </remarks>
    /// <param name="ride">The ride.</param>
    /// <param name="slot">The slot, or null.</param>
    /// <param name="over">How long the change takes. Zero: at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="over"/> is negative.</exception>
    public static RideSnapshot SetSlot(RideSessionId ride, RideSlot? slot, TimeSpan over = default)
    {
        if (LiveCaller("RideSeats.SetSlot", out var gone) is not { } owner) return Late(gone, default);
        ArgumentOutOfRangeException.ThrowIfLessThan(over, TimeSpan.Zero);
        if (slot is { Rest: { } rest } && ValidateOffset(rest)) WarnFarOffset(rest, "RideSeats.SetSlot", owner);
        return Seats.SetSlot(ride, owner.Owner, slot, over.TotalSeconds);
    }

    /// <summary>Where a slot of a creature's body is on its root now: metres, with the body's scale in them, and the joint's
    /// turn. Read it while the creature stands at rest for <see cref="RideSlot.Rest"/>. Null: the body has no such slot, its
    /// animation hasn't placed it yet, or the creature is gone. Since 0.2.0-dev.33.28.</summary>
    /// <param name="body">The creature.</param>
    /// <param name="slot">The game's name of the slot, as in <see cref="RideSlot.Name"/>.</param>
    public static AttachmentOffset? SlotPlace(AttachmentEntity body, string slot)
    {
        if (LiveCaller("RideSeats.SlotPlace", out _, cleanup: true) is null) return null;
        return BodySlots.Number(slot) is { } number && Attachments.Capture(EntityRef.Of(body.Id)) is { } live && live.Equals(body)
            ? BodySlots.Place(body.Id, number) : null;
    }

    /// <summary>Chooses who steers: Kiln's seat, or only the mod. Since 0.2.0-dev.33.28.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not a <see cref="RideDrive"/>.</exception>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static RideSnapshot SetDrive(RideSessionId ride, RideDrive drive)
    {
        if (LiveCaller("RideSeats.SetDrive", out var gone) is not { } owner) return Late(gone, default);
        if (drive is not (RideDrive.Seat or RideDrive.Mod)) throw new ArgumentOutOfRangeException(nameof(drive), drive, null);
        return Seats.SetDrive(ride, owner.Owner, drive);
    }

    /// <summary>How far the flying creature leans ahead of the server on its rider's own screen: they see their steering at once
    /// instead of a ping later. Nobody else sees it, and the flight stays as it is. Since 0.2.0-dev.33.28.</summary>
    /// <remarks><para>Call it once when the ride begins, and again whenever something changes: at any moment, in the air too, and as often as you
    /// like. A change is always eased. <see cref="FlightLead.Off"/> switches it off, which is also how to compare the two in one
    /// flight. It stays set for the whole ride and counts only in the air: see <see cref="FlightLead"/>.</para>
    /// <para>A rider without this Kiln sees the creature as the server sends it. In the rider's own game
    /// <see cref="FlightLead.Drawn"/> says what it adds.</para></remarks>
    /// <param name="ride">The ride.</param>
    /// <param name="lead">How far, and how this flight leans.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value is negative, non-finite, has <see cref="FlightLead.ViewForFullBank"/> at or below zero, or has a <see cref="FlightLead.Pivot"/> outside world coordinate width.</exception>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static RideSnapshot SetFlightLead(RideSessionId ride, FlightLead lead)
    {
        if (LiveCaller("RideSeats.SetFlightLead", out var gone) is not { } owner) return Late(gone, default);
        if (!lead.IsOff && !lead.Sound) throw new ArgumentOutOfRangeException(nameof(lead), lead, null);
        lead.WarnSoftLimits(owner);
        return Seats.SetFlightLead(ride, owner.Owner, lead);
    }

    /// <summary>The lead of a ride as it was set last, <see cref="FlightLead.Off"/> when none was, or null: no such ride of the calling
    /// mod's. Since 0.2.0-dev.33.28.</summary>
    /// <param name="ride">The ride.</param>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static FlightLead? FlightLeadOf(RideSessionId ride) =>
        LiveCaller("RideSeats.FlightLeadOf", out _, cleanup: true) is { } owner ? Seats.FlightLeadOf(ride, owner.Owner) : null;

    /// <summary>Ends the ride in a chosen way, on the ground or in the air. Since 0.2.0-dev.33.28.</summary>
    /// <remarks><see cref="RideExit.Normal"/> in the air lands first. Over water, a forest or a slope the creature can't: the
    /// answer is then Active with a reason, the ride goes on, and <c>ReadFlight(ride).Landing.Refusal</c> says what is in the
    /// way. Offer the player <see cref="RideExit.SafeFall"/> at that moment, or they are stuck in the saddle.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">Not a <see cref="RideExit"/>.</exception>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public static RideSnapshot EndAs(RideSessionId ride, RideExit how)
    {
        if (LiveCaller("RideSeats.EndAs", out var gone, cleanup: true) is not { } owner) return Late(gone, default);
        if (how is not (RideExit.Normal or RideExit.SafeFall or RideExit.LetGo))
            throw new ArgumentOutOfRangeException(nameof(how), how, null);
        return Seats.End(ride, owner.Owner, how: how);
    }

    private static FlightState TakeOffRide(RideSessionId ride, FlightTakeOff takeOff) =>
        LiveCaller("RideSeats.TakeOff", out _) is { } owner
            ? Seats.TakeOff(ride, owner.Owner, takeOff) : RideSeatCoordinator.NoFlight;

    private static LandingCheck LandRide(RideSessionId ride, FlightLanding landing) =>
        LiveCaller("RideSeats.Land", out _) is { } owner
            ? Seats.Land(ride, owner.Owner, landing) : RideSeatCoordinator.NoLanding;

    /// <summary>The body a player sits on in an active ride seat, or null (tick thread).</summary>
    internal static EntityId? BodyOf(EntityId rider) => Seats.BodyOf(rider);

    /// <summary>True when a rider is boarding or seated on <paramref name="body"/> (tick thread).</summary>
    internal static bool IsBodyRidden(EntityId body) => !Seats.Idle && Seats.HasRider(body);

    // The Blocks gait driver can follow the seat's own authority, without granting the lease to mod code.
    internal static (ControlLeaseId Lease, Func<bool> IsActive) GaitSource(RideSessionId id)
    {
        var owner = Caller();
        if (Seats.ActiveGaitLease(id, owner.Owner, TaskBackend.Current?.ServerSession ?? 0) is not { } lease)
            throw new InvalidOperationException("Starting gaits requires the calling mod's active ride in this server world.");
        return (lease, () => owner.Alive && !owner.Unloading &&
            Seats.ActiveGaitLease(id, owner.Owner, TaskBackend.Current?.ServerSession ?? 0) == lease);
    }

    // Boarding needs a mod that is not unloading. Reading or ending a session is cleanup: an unloading mod may still do
    // it, since its unload already closed every ride it owned (EndOwner on UnloadStarting, before OnUnload).
    // A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) is null,
    // logged once, before the tick check, with the gone mod when its thread still names it. The retired instance's own call
    // (Kiln running its code as it unloads, the instance on the thread) gets its 0.2.0-dev.33.23 answer: the tick-thread
    // refusal on a worker, else "Seat sessions require a live Kiln mod." (R6, For R6 A1-A3).
    private static ModContext? LiveCaller(string api, out ModContext? gone, bool cleanup = false)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod))
        {
            gone = mod;
            return null;
        }
        gone = null;
        Services.RequireTickThread("RideSeats");
        return mod is { Alive: true, Owner: not 0 } owner && (cleanup || !owner.Unloading)
            ? owner : throw new InvalidOperationException("Seat sessions require a live Kiln mod.");
    }

    private static ModContext Caller(bool cleanup = false) =>
        LiveCaller("RideSeats.GaitSource", out _, cleanup)
        ?? throw new InvalidOperationException("Seat sessions require a live Kiln mod: the mod has unloaded (code of the mod that outlived it, a thread, a timer or an await).");

    private static RideSnapshot Late(ModContext? gone, EntityId player) =>
        new(default, player, gone?.Info.Id ?? "", RideStatus.Refused, RideReason.OwnerUnloaded);

    private static void Pump(in TickInfo tick)
    {
        Seats.Advance(tick.ClockDeltaTime.TotalSeconds, LogFailure);
        Sizes.Step();
        foreach (var owner in Owners.Keys.ToArray())
            if (!Seats.HasOwner(owner.Owner)) ForgetOwner(owner);
        if (!Seats.Idle || !Sizes.Idle) return;
        _tick?.Dispose();
        _tick = null;
        _tickGeneration = -1;
    }

    private static void ForgetOwner(ModContext owner)
    {
        if (Owners.Remove(owner, out var callback)) owner.UnloadStarting -= callback;
    }

    private static void LogFailure(Exception e) =>
        Backend.Current.Log(0, LogLevel.Warn, $"kiln rides: {e.GetType().Name}: {e.Message}");

    internal static void RegisterOperatorCommand()
    {
        try
        {
            AsKiln(static () => RegisterOperatorCommand(Seats));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln rides: operator command unavailable: {e.Message}");
        }
    }

    // Runs it under Kiln's own name, whichever mod's call led here.
    internal static T AsKiln<T>(Func<T> run)
    {
        var previous = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { return run(); }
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

    internal sealed class RideSteering
    {
        internal const float StandingTurnDegPerSec = 115f;
        internal const float TrotTurnDegPerSec = 105f;
        internal const float GallopTurnDegPerSec = 70f;
        internal const float WalkSpeed = 3.2f;
        internal const float TrotSpeed = 7.5f;
        internal const float GallopSpeed = 12.0f;
        private const float StandingAccelDegPerSec2 = 560f;
        private const float StandingDecelDegPerSec2 = 720f;
        private const float GallopAccelDegPerSec2 = 280f;
        private const float GallopDecelDegPerSec2 = 360f;
        private const float SpeedAccel = 18f;
        private const float SpeedDecel = 24f;
        private const float InputDeadzone = 0.05f;
        private const float RangedForwardSteerThreshold = 0.25f;
        private const float WalkTurnLateralLead = 0.35f;

        private Vector2 _heading = Vector2.UnitY;
        private float _angularVelocity;
        private float _effectiveSpeed;
        private ulong _lastSample;

        internal Vector2 Heading => _heading;
        internal float AngularVelocityDegreesPerSecond => _angularVelocity;
        internal float EffectiveSpeed => _effectiveSpeed;

        internal static bool TryHeadingFromRotation(Quaternion rotation, out Vector2 heading)
        {
            var lenSq = rotation.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq <= 1e-6f)
            {
                heading = Vector2.UnitY;
                return false;
            }
            var forward = Vector3.Transform(Vector3.UnitZ, Quaternion.Normalize(rotation));
            var flat = new Vector2(forward.X, forward.Z);
            var flatLenSq = flat.LengthSquared();
            if (!float.IsFinite(flatLenSq) || flatLenSq <= 1e-6f)
            {
                heading = Vector2.UnitY;
                return false;
            }
            heading = Vector2.Normalize(flat);
            return true;
        }

        internal static Vector2 HeadingFromRotation(Quaternion rotation) =>
            TryHeadingFromRotation(rotation, out var heading) ? heading : Vector2.UnitY;

        internal static float MaxTurnRateDegPerSec(float speed)
        {
            if (!float.IsFinite(speed) || speed <= 0.5f) return StandingTurnDegPerSec;
            if (speed < TrotSpeed)
                return Lerp(StandingTurnDegPerSec, TrotTurnDegPerSec, (speed - 0.5f) / (TrotSpeed - 0.5f));
            if (speed < GallopSpeed)
                return Lerp(TrotTurnDegPerSec, GallopTurnDegPerSec, (speed - TrotSpeed) / (GallopSpeed - TrotSpeed));
            return GallopTurnDegPerSec;
        }

        internal void ResetHeading(Vector2 heading)
        {
            var lenSq = heading.LengthSquared();
            _heading = float.IsFinite(lenSq) && lenSq > 1e-6f ? Vector2.Normalize(heading) : Vector2.UnitY;
            _angularVelocity = 0f;
        }

        internal void SyncSampleStep(ulong sampleStep) => _lastSample = sampleStep;

        internal static GroundDriveCommand SuppressUninitializedIdleLook(GroundDriveCommand command, bool headingKnown,
            float angularVelocity) =>
            !headingKnown && command.Move == Vector2.Zero && angularVelocity == 0f
                ? command with { Look = Vector2.Zero }
                : command;

        internal GroundDriveCommand Step(PlayerInputSample sample, double seconds, bool strafeMode = false,
            bool walkPace = false, float? measuredHorizontalSpeed = null, bool rangedAim = false)
        {
            var dt = double.IsFinite(seconds) ? (float)Math.Clamp(seconds, 0.0, 0.25) : 0f;
            if (sample.Status != PlayerInputStatus.Fresh || (sample.Fields & PlayerInputFields.Move) == 0)
            {
                _angularVelocity = 0f;
                _effectiveSpeed = Approach(_effectiveSpeed, 0f, SpeedDecel * dt);
                return new GroundDriveCommand(Vector2.Zero, _heading, GroundGait.Walk, false);
            }

            var move = float.IsFinite(sample.Move.X) && float.IsFinite(sample.Move.Y) ? sample.Move : Vector2.Zero;
            var rawLen = move.Length();
            if (!float.IsFinite(rawLen))
            {
                move = Vector2.Zero;
                rawLen = 0f;
            }
            else if (rawLen > 1f)
            {
                move /= rawLen;
                rawLen = 1f;
            }

            // Map unit-circle stick input onto independent steer/throttle axes so keyboard diagonals (0.707, 0.707)
            // deliver full throttle and full turn authority while preserving smooth analog stick proportionality.
            var maxAxis = MathF.Max(MathF.Abs(move.X), MathF.Abs(move.Y));
            float steer = 0f, throttle = 0f;
            if (rawLen > InputDeadzone && maxAxis > 1e-4f)
            {
                var scale = rawLen / maxAxis;
                steer = Math.Clamp(move.X * scale, -1f, 1f);
                throttle = Math.Clamp(move.Y * scale, -1f, 1f);
                if (MathF.Abs(steer) <= InputDeadzone) steer = 0f;
                if (MathF.Abs(throttle) <= InputDeadzone) throttle = 0f;
            }

            var sprintHeld = (sample.Fields & PlayerInputFields.Sprint) != 0 && (sample.Held & PlayerInputButtons.Sprint) != 0;
            var jump = (sample.Fields & PlayerInputFields.Jump) != 0 && sample.SampleStep != _lastSample &&
                       (sample.Pressed & PlayerInputButtons.Jump) != 0;
            _lastSample = sample.SampleStep;

            // While aiming a bow or charging a staff, pressing forward (W+A/W+D) keeps trotting or galloping along a smooth arc
            // instead of slamming brakes into a lateral walk. Pure A/D, reversing, walk-pace aiming, and block/target-lock strafe at Walk.
            var strafing = !sprintHeld && MathF.Abs(steer) > 0f &&
                (strafeMode || (rangedAim && (walkPace || throttle <= RangedForwardSteerThreshold)));
            GroundGait gait;
            float targetGaitSpeed;
            if (strafing)
            {
                gait = GroundGait.Walk;
                targetGaitSpeed = WalkSpeed * rawLen;
            }
            else if (MathF.Abs(throttle) <= InputDeadzone)
            {
                gait = GroundGait.Walk;
                targetGaitSpeed = 0f;
            }
            else if (throttle < 0f)
            {
                gait = GroundGait.Walk;
                targetGaitSpeed = WalkSpeed * MathF.Abs(throttle);
            }
            else if (sprintHeld)
            {
                gait = GroundGait.Sprint;
                targetGaitSpeed = GallopSpeed * throttle;
            }
            else if (walkPace)
            {
                gait = GroundGait.Walk;
                targetGaitSpeed = WalkSpeed * throttle;
            }
            else if (throttle >= 0.6f)
            {
                gait = GroundGait.Run;
                targetGaitSpeed = TrotSpeed * throttle;
            }
            else
            {
                gait = GroundGait.Walk;
                targetGaitSpeed = WalkSpeed * throttle;
            }

            var speedTarget = measuredHorizontalSpeed is { } measured && float.IsFinite(measured)
                ? Math.Clamp(measured, 0f, 15f)
                : targetGaitSpeed;
            _effectiveSpeed = Approach(_effectiveSpeed, speedTarget,
                (speedTarget >= _effectiveSpeed ? SpeedAccel : SpeedDecel) * dt);

            var gallopT = Math.Clamp((_effectiveSpeed - WalkSpeed) / (GallopSpeed - WalkSpeed), 0f, 1f);
            var accel = Lerp(StandingAccelDegPerSec2, GallopAccelDegPerSec2, gallopT);
            var decel = Lerp(StandingDecelDegPerSec2, GallopDecelDegPerSec2, gallopT);
            var targetOmega = strafing ? 0f : steer * MaxTurnRateDegPerSec(_effectiveSpeed);
            var accelerating = MathF.Abs(targetOmega) > MathF.Abs(_angularVelocity) &&
                (_angularVelocity == 0f || MathF.Sign(targetOmega) == MathF.Sign(_angularVelocity));
            _angularVelocity = Approach(_angularVelocity, targetOmega, (accelerating ? accel : decel) * dt);

            var deltaRad = _angularVelocity * (MathF.PI / 180f) * dt;
            if (MathF.Abs(deltaRad) > 1e-7f)
            {
                var (sin, cos) = MathF.SinCos(deltaRad);
                var rotated = new Vector2(
                    _heading.X * cos + _heading.Y * sin,
                    _heading.Y * cos - _heading.X * sin);
                _heading = rotated.LengthSquared() > 1e-6f ? Vector2.Normalize(rotated) : Vector2.UnitY;
            }

            var right = new Vector2(_heading.Y, -_heading.X);
            Vector2 moveWorld;
            if (strafing)
            {
                moveWorld = right * move.X + _heading * move.Y;
            }
            else if (MathF.Abs(throttle) <= InputDeadzone)
            {
                moveWorld = Vector2.Zero;
            }
            else if (gait == GroundGait.Walk && throttle > 0f && MathF.Abs(steer) > 0f)
            {
                // Subtle lateral lead during slow walk turns engages walk.blend's strafe footwork without sliding at trot/gallop.
                moveWorld = Vector2.Normalize(_heading * throttle + right * (steer * throttle * WalkTurnLateralLead)) * throttle;
            }
            else
            {
                moveWorld = _heading * throttle;
            }

            return new GroundDriveCommand(moveWorld, _heading, gait, jump);
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;

        private static float Approach(float current, float target, float maxDelta)
        {
            if (maxDelta <= 0f) return current;
            var diff = target - current;
            return MathF.Abs(diff) <= maxDelta ? target : current + MathF.CopySign(maxDelta, diff);
        }
    }

    private static Vector3? SizeOf(EntityId entity) =>
        World.Available && World.Transform(entity) is { } at ? at.Scale : null;

    // Under Kiln's own name, which kiln.world declares CurrentTransform for (no mod has to): the rider's own mod may be gone.
    // A write of World.SetTransformScale's kind, but not one of a mod's: nothing keeps it beside the save.
    private static unsafe Task<string?> WriteSize(EntityId rider, Vector3 size) => AsKiln(() =>
    {
        try
        {
            var layout = TransformScale.Require();
            var scale = new Scale3(size.X, size.Y, size.Z);
            var write = WorldWrites.Submit(WorldWrites.Use("RideSeats", rider), rider, TransformScale.Component, layout.Offset,
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<Scale3>(in scale)), whole: false, change: null,
                who: WorldNative.Name);
            return write.ContinueWith(static t => t.Result.Ok ? null : t.Result.ToString(), TaskContinuationOptions.ExecuteSynchronously);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            return Task.FromResult<string?>(e.Message);
        }
    });

    private sealed class LiveRide : IRideBinding
    {
        private const PlayerActions RequiredActions = PlayerActions.Movement | PlayerActions.Glider;
        private const string FlightLost = "the flight lost the creature";  // kiln.log has the flight's own line before this one
        private const PlayerInputFields RequiredFlightInputs = PlayerInputFields.Move | PlayerInputFields.Jump | PlayerInputFields.Sneak;
        private readonly ModContext _owner;
        private readonly RideSeat _seat;
        private readonly AttachmentEntity _rider;
        private readonly PlayerInputSession _input;
        private readonly AdmittedRiderIdentity? _admitted;
        private readonly RideSteering _steering = new();
        private readonly LiveRideFlightApi _api;
        private RideSeatFlightController? _flight;  // a flying seat's own, or a ground seat's while its creature is off the ground
        private RideDrive _drive;
        private FlightPhase _phase;
        private ControlLeaseId _lease;
        private ulong _groundTransitionSequence;
        private bool _hasCapturedHeading;
        private bool _headingInitialized;
        private WorldPosition? _lastPosition;

        public LiveRide(ModContext owner, RideSeat seat, AttachmentEntity rider, PlayerInputSession input,
            AdmittedRiderIdentity? admitted)
        {
            _owner = owner;
            _seat = seat;
            _rider = rider;
            _input = input;
            _admitted = admitted;
            Candidate = new(seat.Body.World, seat.Body.Id, seat.Body.Key.Generation, rider.Id, owner.Owner, owner.Info.Id);
            _drive = seat.Drive;
            _api = new LiveRideFlightApi(owner.Owner, AsOwner, AsOwner);
            RiderSize = SizeOf(rider.Id);
            _hasCapturedHeading = CaptureBodyHeading();
            if (seat.Flight is { } flight)
                _flight = new RideSeatFlightController(seat.Body.Id, flight, _api, _hasCapturedHeading ? _steering.Heading : null);
            var initialSample = PlayerStates.InputOf(_input);
            if (initialSample.Status == PlayerInputStatus.Fresh)
                _steering.SyncSampleStep(initialSample.SampleStep);
        }

        public RideCandidate Candidate { get; }
        public Vector3? RiderSize { get; }
        public bool? RiderStays => PlayerStates.InputSessionOf(_rider.Id) is not { } now ? null
            : now.Native.WorldSession == _input.Native.WorldSession && now.Connection == _input.Connection &&
              now.Native.JoinedStep == _input.Native.JoinedStep;
        public bool IsFlight => _seat.Flight is not null;
        public bool GroundBlows => _seat.GroundBlows;
        public AttachmentEase? EaseIn => _seat.EaseIn;
        public AttachmentOffset Offset => _seat.Offset;
        public RideSlot? Slot => _seat.Slot;
        public bool OnRoot => _seat.Target.Kind == AttachmentTarget.Root.Kind;
        public FlightPhase Phase => _phase == FlightPhase.Suspended ? CreatureControl.AsKnownTo(_owner, _phase, CurrentAuthority()) : _phase;
        public RideDrive DriveMode
        {
            get => _drive;
            set
            {
                if (_drive == value) return;
                _drive = value;
                if (value == RideDrive.Seat && _flight is null) ResumeGround(null);
            }
        }
        public bool OwnerAlive => _owner.Alive;
        public ControlLeaseId ControlLease => _lease;
        public bool SameRider(IRideBinding other) =>
            other is LiveRide ride && ride.Input == Input && ride._admitted == _admitted && ride.Seat == Seat;
        private PlayerInputSession Input => _input;
        private RideSeat Seat => _seat;

        // Still the exact rider the seat admitted (same source, record, connection, machine and join).
        private bool ExactRider() => _admitted is { } expected && MatchesAdmittedRider(_input, expected);
        private bool ExactLabRider() => _admitted is { Source: RiderSource.Lab } && ExactRider();

        private bool CaptureBodyHeading()
        {
            if (World.Available && World.Transform(_seat.Body.Id) is { } xform &&
                RideSteering.TryHeadingFromRotation(xform.Rotation, out var heading))
            {
                _steering.ResetHeading(heading);
                return true;
            }
            return false;
        }

        public RideReason Validate(bool checkRange)
        {
            if (!_owner.Alive || _owner.Unloading) return RideReason.OwnerUnloaded;
            if (PlayerStates.InputSessionOf(_rider.Id) != _input ||
                AsOwner(() => Attachments.Capture(EntityRef.Of(_rider.Id))) is not { } liveRider || !liveRider.Equals(_rider))
                return RideReason.Disconnected;
            if (AsOwner(() => Attachments.Capture(EntityRef.Of(_seat.Body.Id))) is not { } body || !body.Equals(_seat.Body))
                return RideReason.Stale;
            // Every seat: still the exact rider admitted at boarding (a player's record or a lab bot); an animated seat
            // also needs live attachment slots.
            if (!ExactRider()) return RideReason.ProtectionUnavailable;
            if (_seat.Target.Kind != AttachmentTarget.Root.Kind && !Capabilities.Is("attachments.slot"))
                return RideReason.ProtectionUnavailable;
            if (!Eligible()) return RideReason.Ineligible;
            if (_seat.Flight is { } flight)
            {
                if (!Capabilities.Is(FlightRiddenCapability)) return RideReason.ProtectionUnavailable;
                if (!Attachments.RootAvailable || !Attachments.CanForceEnd ||
                    !CreatureControl.Available || !Capabilities.Is("creature_control") ||
                    !Capabilities.Is("creature_control.flight") ||
                    !Capabilities.Is("creature_control.flight.landing") ||
                    (flight.Profile is null && !Capabilities.Is("creature_control.flight.profiles")) ||
                    (PlayerStates.InputFields & RequiredFlightInputs) != RequiredFlightInputs)
                    return RideReason.Unavailable;
            }
            else
            {
                if (!Attachments.RootAvailable || !Attachments.CanForceEnd ||
                    !CreatureControl.Available || !Capabilities.Is("creature_control") ||
                    !Capabilities.Is("creature_control.ground") ||
                    (PlayerStates.InputFields & PlayerInputFields.Move) != PlayerInputFields.Move)
                    return RideReason.Unavailable;
            }
            if (!checkRange) return RideReason.None;
            if (!World.Available || World.Position(_rider.Id) is not { } a || World.Position(body.Id) is not { } b ||
                !(a.DistanceTo(b) <= _seat.BoardingRange)) return RideReason.OutOfRange;
            return RideReason.None;
        }

        private bool Eligible()
        {
            if (Client.State == ClientState.Hosting && Client.LocalPlayer == _rider.Id) return true;
            if (Network.PeerOf(_rider.Id) is { State: NetPeerState.Ready } peer && peer.Id == _input.Peer &&
                peer.Mods.Any(m => m.Id == _owner.Info.Id && m.Version == _owner.Info.Version)) return true;
            // A synthetic player exists only in a dedicated lab. It has no game client or manifest.
            return ExactLabRider();
        }

        public IDisposable? Lease()
        {
            var request = AsOwner(() => CreatureControl.Acquire(EntityRef.Of(_seat.Body.Id), ControlRole.Ridden,
                CreatureControl.NewRequestId()));
            if (!request.Ok)
            {
                LeaseRefusal = Because(RefusedLease(request), request.Reason ?? "the creature's control was refused");
                return null;
            }
            _lease = request.Lease;
            return new LeaseRelease(this);
        }

        public RideReason LeaseRefusal { get; private set; } = RideReason.AuthorityLost;

        // The refusal's own reason where RideReason has one. Taken by another lease, or anything else: AuthorityLost.
        private static RideReason RefusedLease(ControlRequestResult request) => request.Initial?.Result switch
        {
            ControlResultCode.BodyGone or ControlResultCode.WorldEnded or ControlResultCode.Retired => RideReason.Stale,
            ControlResultCode.CapabilityOff => RideReason.Unavailable,
            ControlResultCode.OwnerUnloaded => RideReason.OwnerUnloaded,
            // refused before the broker was asked: only the words say it
            null when request.Reason?.StartsWith("BodyGone", StringComparison.Ordinal) == true => RideReason.Stale,
            _ => RideReason.AuthorityLost,
        };

        public RideAuthority Authority => CurrentAuthority() switch
        {
            { CanDrive: true } => RideAuthority.Ready,
            { IsTerminal: false } => RideAuthority.Waiting,
            _ => RideAuthority.Lost,
        };

        public IRideActionHold? HoldActions()
        {
            if (Players.Find(_rider.Id) is not { InGame: true } player ||
                player.Handle != _input.Connection || player.JoinedStep != _input.Native.JoinedStep ||
                (player.GetActionHoldAvailability(RequiredActions).Available & RequiredActions) != RequiredActions) return null;
            try { return new ActionBinding(AsOwner(() => player.HoldActions(RequiredActions))); }
            catch (KilnUnavailableException) { return null; }
        }

        public IRideAttachment? Attach(out RideReason reason) => Attach(_seat.Offset, out reason);

        public IRideAttachment? Attach(AttachmentOffset at, out RideReason reason)
        {
            var start = AsOwner(() => Attachments.Attach(new(_seat.Body, _rider, _seat.Target, at, _seat.InheritScale) { EaseIn = _seat.EaseIn }));
            reason = RideSeatCoordinator.ReasonFromAttachment(start.Snapshot.Reason);
            return start.Handle is { } handle ? new AttachmentBinding(this, handle) : null;
        }

        public string? Cause { get; private set; }

        private RideReason Because(RideReason reason, string cause)
        {
            Cause = cause;
            return reason;
        }

        public RideReason Drive(double seconds)
        {
            if (CurrentAuthority() is not { CanDrive: true } authority || authority.TransitionSequence == 0)
                return Because(RideReason.AuthorityLost, "its control lease no longer drives");
            if (_seat.Flight is null)
            {
                if (_groundTransitionSequence == 0) _groundTransitionSequence = authority.TransitionSequence;
                else if (authority.TransitionSequence != _groundTransitionSequence)
                    return Because(RideReason.AuthorityLost, "its control lease changed hands");
            }
            // The seat follows the flight of its own lease, whoever started it. A ride that never flew needs no reading.
            var reading = _api.ReadFlight(authority);
            var lost = RideReason.None;
            if (_seat.Flight is not null || InTheAir(authority, reading, out lost)) return Fly(authority, reading, seconds);
            if (lost != RideReason.None)
                return Because(lost, lost == RideReason.AuthorityLost ? FlightLost : "the flight can't be asked any more");
            _phase = reading.Step != 0 ? reading.Phase : FlightPhase.Grounded;
            if (_flight is { } landed)
            {
                _flight = null;
                ResumeGround(landed.Heading);
            }
            if (!_headingInitialized && CaptureBodyHeading())
            {
                _hasCapturedHeading = true;
                _headingInitialized = true;
            }

            float? measuredSpeed = null;
            if (World.Available && World.Position(_seat.Body.Id) is { } pos &&
                double.IsFinite(pos.X) && double.IsFinite(pos.Z))
            {
                if (_lastPosition is { } prev && double.IsFinite(seconds) && seconds is > 1e-4 and <= 0.25)
                {
                    var speed = double.Hypot(pos.X - prev.X, pos.Z - prev.Z) / seconds;
                    if (double.IsFinite(speed) && speed <= 30.0) measuredSpeed = (float)speed;
                }
                _lastPosition = pos;
            }

            if (_drive == RideDrive.Mod)
                return Ground(authority, new GroundDriveCommand(Vector2.Zero, Vector2.Zero, GroundGait.Walk, false));

            var sample = PlayerStates.InputOf(_input);
            var riderState = PlayerStates.Read(_rider.Id);
            var rangedAim = riderState is not null &&
                (riderState.Is(PlayerStateId.InputRangedCombatArm) || riderState.Is(PlayerStateId.RangedAim) ||
                 riderState.Is(PlayerStateId.RangedAimAndCharge));
            var strafeMode = !rangedAim && riderState is not null &&
                (riderState.Is(PlayerStateId.InputBlock) || riderState.Is(PlayerStateId.Blocking) ||
                 riderState.Is(PlayerStateId.InTargetLockCombatMode));
            var walkPace = riderState is not null &&
                (riderState.Is(PlayerStateId.WantsToWalk) || riderState.Is(PlayerStateId.InputWalk));
            var command = _steering.Step(sample, seconds, strafeMode, walkPace, measuredSpeed, rangedAim);
            var headingKnown = _hasCapturedHeading || _headingInitialized;
            if (!_headingInitialized && (_steering.AngularVelocityDegreesPerSecond != 0f || command.Move != Vector2.Zero))
                _headingInitialized = true;
            command = RideSteering.SuppressUninitializedIdleLook(command, headingKnown, _steering.AngularVelocityDegreesPerSecond);
            return Ground(authority, command);
        }

        private RideReason Ground(ControlLeaseSnapshot authority, GroundDriveCommand command)
        {
            var result = AsOwner(() => CreatureControl.DriveGround(authority, command));
            if (result == GroundDriveResult.JumpUnavailable && command.Jump)
                result = AsOwner(() => CreatureControl.DriveGround(authority, command with { Jump = false }));
            return result switch
            {
                GroundDriveResult.Queued => RideReason.None,
                GroundDriveResult.NoAuthority => Because(RideReason.AuthorityLost, "the ground steering said NoAuthority"),
                _ => Because(RideReason.Unavailable, $"the ground steering said {result}"),
            };
        }

        // A ground seat's creature is on a flight of Kiln's. `lost`: it was on one and nobody can steer it any more. Ending the
        // ride then lets the rider down safely; the ground steering would leave them up there on a creature that doesn't move.
        private bool InTheAir(ControlLeaseSnapshot authority, in FlightReading reading, out RideReason lost)
        {
            lost = RideReason.None;
            if (CreatureControl.InFlight(reading)) return true;
            if (reading.Step != 0)
            {
                if (reading.Phase == FlightPhase.LostAuthority) lost = RideReason.AuthorityLost;
                return false;
            }
            if (_flight is null) return false;
            // Nothing read in this step: the flight followed so far is asked itself.
            var state = _api.InspectFlight(authority);
            if (state.Result == FlightResult.NoAuthority) lost = RideReason.AuthorityLost;
            else if (state.Result == FlightResult.Unavailable) lost = RideReason.Unavailable;
            return lost == RideReason.None && Flying(state);
        }

        private static bool Flying(FlightState state) =>
            state.Phase is FlightPhase.TakingOff or FlightPhase.Airborne or FlightPhase.Landing;

        private RideSeatFlightController Follow(ControlLeaseSnapshot authority)
        {
            if (_flight is not null) return _flight;
            _flight = new RideSeatFlightController(_seat.Body.Id, null, _api, _hasCapturedHeading ? _steering.Heading : null);
            _flight.Adopt(authority.TransitionSequence);
            return _flight;
        }

        private RideReason Fly(ControlLeaseSnapshot authority, in FlightReading reading, double seconds)
        {
            var flight = Follow(authority);
            if (!_hasCapturedHeading && CaptureBodyHeading())
            {
                _hasCapturedHeading = true;
                flight.SeedHeading(_steering.Heading);
            }
            var reason = flight.Drive(authority, PlayerStates.InputOf(_input), seconds, reading, _drive);
            _phase = reading.Step != 0 ? reading.Phase : flight.Phase;
            if (reason == RideReason.None) return reason;
            return Because(reason, _phase == FlightPhase.LostAuthority ? FlightLost
                : $"the flight is {_phase} and took no order (reading: {reading.Result})");
        }

        // The ground steering takes the creature as it stands: its facing, its place, and only new presses.
        private void ResumeGround(Vector2? flown)
        {
            if (CaptureBodyHeading()) _hasCapturedHeading = _headingInitialized = true;
            else if (flown is { } heading) _steering.ResetHeading(heading);
            _lastPosition = null;
            var sample = PlayerStates.InputOf(_input);
            if (sample.Status == PlayerInputStatus.Fresh) _steering.SyncSampleStep(sample.SampleStep);
        }

        public VoluntaryLandingStart BeginVoluntaryLanding(out RideReason reason)
        {
            var authority = CurrentAuthority();
            var reading = authority is { CanDrive: true } ? _api.ReadFlight(authority) : default;
            if (_flight is null)
            {
                // A flight that started in this very step is not in the reading yet: ask the flight itself too.
                if (authority is not { CanDrive: true } flying ||
                    !(CreatureControl.InFlight(reading) || Flying(_api.InspectFlight(flying))))
                {
                    reason = RideReason.None;
                    return VoluntaryLandingStart.ReadyToDetach;
                }
                _ = Follow(flying);
            }
            if (!_owner.Alive || _owner.Unloading)
            {
                reason = RideReason.OwnerUnloaded;
                return VoluntaryLandingStart.Fatal;
            }
            var start = _flight!.BeginVoluntaryLanding(authority, out reason, reading);
            if (start == VoluntaryLandingStart.InProgress) _phase = FlightPhase.Landing;
            return start;
        }

        public VoluntaryLandingStep StepLanding(double seconds, out RideReason reason)
        {
            if (_flight is null)
            {
                reason = RideReason.None;
                return VoluntaryLandingStep.Landed;
            }
            if (!_owner.Alive || _owner.Unloading)
            {
                reason = RideReason.OwnerUnloaded;
                return VoluntaryLandingStep.Fatal;
            }
            var authority = CurrentAuthority();
            var reading = authority is { CanDrive: true } ? _api.ReadFlight(authority) : default;
            var step = _flight.StepLanding(authority, seconds, out reason, reading);
            _phase = reading.Step != 0 ? reading.Phase : _flight.Phase;
            return step;
        }

        public FlightState TakeOff(FlightTakeOff takeOff)
        {
            if (!Capabilities.Is(FlightRiddenCapability))
                return new(FlightPhase.Grounded, FlightResult.Unavailable, 0, default, null);
            if (CurrentAuthority() is not { CanDrive: true } authority) return RideSeatCoordinator.NoFlight;
            // While a landing runs, a take-off breaks it off and the creature flies on. NotReady once the engine sets it down.
            var landing = _api.ReadFlight(authority) is { Step: not 0, Phase: FlightPhase.Landing };
            var state = AsOwner(() => landing ? CreatureControl.CancelLanding(authority) : CreatureControl.TakeOff(authority, takeOff));
            if (state.Result == FlightResult.Accepted) _phase = state.Phase;  // the snapshot says it in this very step
            return state;
        }

        public LandingCheck Land(FlightLanding landing)
        {
            if (!Capabilities.Is(LandingCapability)) return new() { Refusal = LandingRefusal.Unavailable };
            if (CurrentAuthority() is not { CanDrive: true } authority) return RideSeatCoordinator.NoLanding;
            var check = AsOwner(() => CreatureControl.Land(authority, landing));
            if (check.Ok) _phase = FlightPhase.Landing;
            return check;
        }

        public FlightReading ReadFlight()
        {
            if (CurrentAuthority() is not { CanDrive: true } authority)
                return Authority == RideAuthority.Waiting ? CreatureControl.WaitingReading() : CreatureControl.NoAuthorityReading();
            var reading = CreatureControl.AsKnownTo(_owner, _api.ReadFlight(authority), authority);
            if (Capabilities.Is(FlightRiddenCapability)) return reading;
            // No rider flies here. The service refuses a rider's lease then, but the ride is the mod's own: say why, not "not yours".
            if (reading is { Step: 0, Result: FlightResult.NoAuthority }) return CreatureControl.UnavailableReading();
            return reading.TakeOff == FlightResult.Accepted ? reading with { TakeOff = FlightResult.Unavailable } : reading;
        }

        private ControlLeaseSnapshot? CurrentAuthority()
        {
            if (_lease.Value == 0 || !CreatureControl.Available) return null;
            try { return CreatureControl.Inspect(_lease); }
            catch (KilnUnavailableException) { return null; }
        }

        private T AsOwner<T>(Func<T> operation)
        {
            var previous = ModAttribution.Capture();
            previous.SwitchTo(_owner);
            try { return operation(); }
            finally { previous.Restore(); }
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
            public AttachmentArrival Arrival => handle.Report;

            public AttachmentReason End(bool forced) => ride.AsOwner(() => forced ? handle.ForceEnd() : handle.End()).Reason;

            public AttachmentSnapshot Update(AttachmentOffset offset) => ride.AsOwner(() => handle.Update(offset));

            // by name: the C values of KILN_ATTACH_EXIT_*
            public AttachmentReason EndAs(RideExit how) => ride.AsOwner(() => handle.EndAs(how switch
            {
                RideExit.SafeFall => 1u,
                RideExit.LetGo => 2u,
                _ => 0u,
            })).Reason;
        }

        private sealed class ActionBinding(PlayerActionHold hold) : IRideActionHold
        {
            public bool IsInstalled => hold.IsInstalled;
            public void Dispose() => hold.Dispose();
        }
    }
}
