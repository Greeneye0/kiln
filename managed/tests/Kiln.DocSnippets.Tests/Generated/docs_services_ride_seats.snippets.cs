// Made by tools/docs-site/snippets.py from docs/kiln/services/ride-seats.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_ride_seats_1
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 134 "docs/kiln/services/ride-seats.md"


private void TakeOffAtARun(RideSessionId ride, Vector3 way)
{
    var snapshot = RideSeats.Inspect(ride);
    if (snapshot.Status != RideStatus.Active || !Capabilities.Is("kiln.creature_control")) return;
    if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.ridden")) return;
    if (CreatureControl.Inspect(snapshot.Lease) is not { CanDrive: true } lease) return;
    if (RideSeats.ReadFlight(ride).TakeOff != FlightResult.Accepted) return;
    var state = RideSeats.TakeOff(ride, new FlightTakeOff { Mode = FlightMode.Momentum, Style = TakeOffStyle.Running });
    if (state.Result == FlightResult.Accepted)
        _ = CreatureControl.DriveFlightVelocity(lease, new FlightVelocity(way, way));  // counts from this step on
}

private void LandOrOfferToLetGo(RideSessionId ride, EntityId rider)
{
    if (!Capabilities.Is("creature_control.flight.landing")) return;
    var check = RideSeats.Land(ride);
    if (!check.Ok && Capabilities.Is("kiln.chat")) _ = Chat.Tell(rider, $"Can't land here: {check.Reason}. Sneak and jump to let go.");
}

private void LetGo(RideSessionId ride) => _ = RideSeats.EndAs(ride, RideExit.SafeFall);
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_2
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 161 "docs/kiln/services/ride-seats.md"


private const float HardHit = 12;   // m/s into the surface
private ulong _lastHit;

private static FlightTakeOff WithRoomForTheRider() => new()
{
    Mode = FlightMode.Momentum,
    Style = TakeOffStyle.Running,
    // From 1 to 3 m above the feet, half a metre thick all around, a little ahead of them. It turns with the creature.
    Body = new FlightBody(new Vector3(0, 1.5f, 0.1f), new Vector3(0, 2.5f, 0.1f), 0.5f),
};

// Call it once a server step. What a hit means is up to the mod: this one asks only for hard ones.
private bool HitHard(RideSessionId ride)
{
    if (!Capabilities.Is("creature_control.flight.ridden")) return false;
    if (RideSeats.ReadFlight(ride).Contact is not { } hit || hit.Step == _lastHit) return false;
    _lastHit = hit.Step;
    return hit.ImpactSpeed >= HardHit && hit.Kind != FlightContactKind.Player;
}
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_3
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 199 "docs/kiln/services/ride-seats.md"


private const float Pull = 14;   // m/s², the weight this leap pretends to have
private Vector3 _leap;

// One beat of the wings, from the rider's jump key: about 4 m up. `ahead` is level and 1 long.
private bool LeapOutOfTheWater(RideSessionId ride, Vector3 ahead)
{
    if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.ridden")) return false;
    if (RideSeats.ReadFlight(ride).TakeOff != FlightResult.Accepted) return false;
    if (RideSeats.TakeOff(ride, new FlightTakeOff { Style = TakeOffStyle.Running }).Result != FlightResult.Accepted) return false;
    _leap = ahead * 5 + Vector3.UnitY * 11;
    return KeepLeaping(ride, 0);  // counts from this step on
}

// Once every server step after that, until it says false or the reading says Grounded.
private bool KeepLeaping(RideSessionId ride, float seconds)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control.flight")) return false;
    if (!Capabilities.Is("creature_control.flight.landing")) return false;
    if (CreatureControl.Inspect(RideSeats.Inspect(ride).Lease) is not { CanDrive: true } lease) return false;
    _leap.Y -= Pull * seconds;
    if (_leap.Y < 0 && RideSeats.ReadFlight(ride).Phase == FlightPhase.Airborne)
    {
        // On the way down: over the ledge it lands at a run. Still over the water at the end of the leap, it stops flying,
        // falls back in and swims.
        var check = RideSeats.Land(ride, new FlightLanding { Style = LandingStyle.Running });
        if (check.Refusal == LandingRefusal.Water && _leap.Y < -8)
            return !RideSeats.Land(ride, new FlightLanding { Style = LandingStyle.Drop }).Ok;
    }
    return CreatureControl.DriveFlightVelocity(lease, new FlightVelocity(_leap, _leap)) == FlightResult.Accepted;
}
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_4
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 241 "docs/kiln/services/ride-seats.md"


private static readonly Vector3 Middle = new(0, 1.4f, 0.1f);   // metres from the creature's feet: right, up, ahead

// One server step of a roll on the way `way`. Call it from 0 to 360 degrees: a body that is left halfway is levelled about
// its feet.
private void RollOn(RideSessionId ride, Vector3 way, float degrees)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control.flight")) return;
    if (CreatureControl.Inspect(RideSeats.Inspect(ride).Lease) is not { CanDrive: true } lease) return;
    var attitude = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(way.X, way.Z), 0, degrees * MathF.PI / 180);
    _ = CreatureControl.DriveFlightVelocity(lease, new FlightVelocity(way, way) { Attitude = attitude, Pivot = Middle });
}
#line default
    }
}
