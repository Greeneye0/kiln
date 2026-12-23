// Made by tools/docs-site/snippets.py from docs/kiln/services/ride-seats.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_ride_seats_1
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 129 "docs/kiln/services/ride-seats.md"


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
#line 156 "docs/kiln/services/ride-seats.md"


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
