// Made by tools/docs-site/snippets.py from docs/kiln/services/ride-seats.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_ride_seats_1
{
    using static DocSnippets.docs_services_ride_seats_1.Stubs;
    internal static class Stubs
    {
        public static AttachmentEntity horse => default!;
        public static AttachmentOffset saddle => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 67 "docs/kiln/services/ride-seats.md"
var seat = new RideSeat(horse, saddle, BoardingRange: 3, InheritScale: true) { GroundBlows = true };
#line default
        }
    }
}

namespace DocSnippets.docs_services_ride_seats_2
{
    public sealed partial class Snippet : Mod
    {
#line 116 "docs/kiln/services/ride-seats.md"
private AttachmentOffset? _backAtRest;

// Call it once while the creature stands still, and keep the answer: it is the same for every creature of this model and size.
private void ReadBack(AttachmentEntity horse) => _backAtRest ??= RideSeats.SlotPlace(horse, "Generic00");

// `saddle` is the offset you use without a slot, too.
private RideSnapshot Mount(AttachmentEntity horse, EntityId rider, AttachmentOffset saddle)
{
    var seat = new RideSeat(horse, saddle, BoardingRange: 3, InheritScale: true);
    if (_backAtRest is { } rest) seat = seat with { Slot = new RideSlot("Generic00") { Rest = rest } };
    return RideSeats.Board(seat, rider);
}

// Or later: the rider has climbed on at the stirrup, which is on the root, and goes with the back once they sit.
private void SitDown(RideSessionId ride)
{
    if (_backAtRest is not { } rest) return;
    var now = RideSeats.SetSlot(ride, new RideSlot("Generic00") { Rest = rest }, TimeSpan.FromSeconds(0.2));
    if (now.Reason != RideReason.None) Log.Warn($"the rider stays on the root: {now.Reason}");
}
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_3
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 247 "docs/kiln/services/ride-seats.md"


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

namespace DocSnippets.docs_services_ride_seats_4
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 274 "docs/kiln/services/ride-seats.md"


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

namespace DocSnippets.docs_services_ride_seats_5
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 312 "docs/kiln/services/ride-seats.md"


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

namespace DocSnippets.docs_services_ride_seats_6
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 354 "docs/kiln/services/ride-seats.md"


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

namespace DocSnippets.docs_services_ride_seats_7
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 378 "docs/kiln/services/ride-seats.md"


// How this mod's flight leans. The numbers need not be exact.
private static readonly FlightLead Wings = new()
{
    Bank = 15, Nose = 8,                            // the most it goes ahead, in degrees; 0 switches one of them off
    MostBank = 45, MostClimb = 30, MostDive = 40,   // the flight's own greatest: the lead never leans past them
    ViewForFullBank = 35,                           // looking this far aside gives all of the bank
    Answer = TimeSpan.FromSeconds(0.6),             // how long this flight takes to lean, without the ping
    Pivot = new Vector3(0, 1.4f, 0.1f),             // the same point as in FlightVelocity.Pivot
};

// Once, when the ride has begun. It stays set until the ride ends and counts only in the air.
private void LeadTheRider(RideSessionId ride) => _ = RideSeats.SetFlightLead(ride, Wings);

// A roll or a dive of the mod's own isn't what the keys ask for: off before it begins, on again when it is over.
private void Roll(RideSessionId ride, bool begins) => _ = RideSeats.SetFlightLead(ride, begins ? FlightLead.Off : Wings);

// For a key or a chat command: with and without, in one flight.
private void Compare(RideSessionId ride)
{
    if (RideSeats.FlightLeadOf(ride) is { } now) _ = RideSeats.SetFlightLead(ride, now.IsOff ? Wings : FlightLead.Off);
}

// In the rider's own game, for a line on the screen while testing.
[ClientOnly]
private static string LeadNow()
{
    var lead = FlightLead.Drawn;
    return $"{lead.State}: bank {lead.Bank:0.0}, nose {lead.Nose:0.0}, {lead.Delay.TotalMilliseconds:0} ms ahead";
}
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_8
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 446 "docs/kiln/services/ride-seats.md"


// Up from the left stirrup in a small arc. Call it every 0.1 seconds with the time since the start, until it returns true.
private bool ClimbOn(RideSessionId ride, AttachmentOffset stirrup, AttachmentOffset saddle, double seconds)
{
    const double all = 0.8;
    if (RideSeats.Inspect(ride).Status != RideStatus.Active) return false;
    var then = Math.Min(seconds + 0.15, all);  // aim a little ahead, but never past the end
    var part = (float)(then / all);
    var place = Vector3.Lerp(stirrup.Position, saddle.Position, part) + Vector3.UnitY * (0.3f * MathF.Sin(MathF.PI * part));
    var turn = Quaternion.Slerp(stirrup.Orientation, saddle.Orientation, part);
    var move = RideSeats.Move(ride, new AttachmentOffset(place, turn), TimeSpan.FromSeconds(Math.Max(0, then - seconds)));
    return move.Status == RideMoveStatus.There;
}
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_9
{
    public sealed partial class Snippet : Mod
    {
#line 573 "docs/kiln/services/ride-seats.md"
// The rider's way down has ended at `ground`, a place beside the creature the mod has checked. True once they are off.
private bool StepOff(RideSessionId ride, AttachmentOffset ground)
{
    var move = RideSeats.Move(ride, ground);
    if (move.Status == RideMoveStatus.Moving) return false;  // the last step is on its way
    if (move.Status == RideMoveStatus.There) _ = RideSeats.EndAs(ride, RideExit.LetGo);
    return RideSeats.Inspect(ride).Status is RideStatus.Exiting or RideStatus.Ended;
}
#line default
    }
}

namespace DocSnippets.docs_services_ride_seats_10
{
    public sealed partial class Snippet : Mod
    {
#line 623 "docs/kiln/services/ride-seats.md"
private RideSnapshot Catch(AttachmentEntity flyer, EntityId falling, AttachmentOffset saddle)
{
    var seat = new RideSeat(flyer, saddle, BoardingRange: 5, InheritScale: true)
    {
        Flight = new RideFlight(RideFlightMode.Hover),
        EaseIn = new AttachmentEase(TimeSpan.FromSeconds(0.35)),
    };
    return RideSeats.Board(seat, falling);
}
#line default
    }
}
