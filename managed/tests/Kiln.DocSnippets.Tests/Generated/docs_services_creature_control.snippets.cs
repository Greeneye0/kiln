// Made by tools/docs-site/snippets.py from docs/kiln/services/creature-control.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_creature_control_3
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 195 "docs/kiln/services/creature-control.md"


static GroundDriveResult TurnOnTheSpot(ControlLeaseSnapshot authority, Vector2 facing)
{
    if (!Capabilities.Is("creature_control.ground")) return GroundDriveResult.Unavailable;
    var turn = new GroundDriveCommand(Vector2.Zero, facing, GroundGait.Walk) { Pivot = -0.8f };
    var answer = CreatureControl.DriveGround(authority, turn);
    return answer == GroundDriveResult.PivotUnavailable
        ? CreatureControl.DriveGround(authority, turn with { Pivot = 0 })
        : answer;
}
#line default
    }
}

namespace DocSnippets.docs_services_creature_control_5
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 414 "docs/kiln/services/creature-control.md"


private float _heading;   // radians

// Once every server step, for a creature in flight: it walks on, and turns where it can't go.
private void Walk(ControlLeaseSnapshot now)
{
    if (!Capabilities.Is("creature_control.flight")) return;
    var walk = CreatureControl.ReadFlight(now).Walk;   // what became of the order of the step before
    if (walk is FlightWalk.Ledge or FlightWalk.TooSteep or FlightWalk.Water) _heading += 0.1f;
    var ahead = new Vector3(MathF.Sin(_heading), 0, MathF.Cos(_heading));
    _ = CreatureControl.DriveFlightVelocity(now, new FlightVelocity(ahead * 5, ahead) { StayOnGround = true });
}
#line default
    }
}

namespace DocSnippets.docs_services_creature_control_6
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 562 "docs/kiln/services/creature-control.md"


private const float Above = 8, Fastest = 14;   // metres over the place, m/s
private Task<ControlLeaseId?>? _held;          // asked for or held
private int _pause;                            // steps until it asks again

// Once every server step. wantsOn: the owner asked for the saddle. Board them when this says true.
private bool Accompany(PetSnapshot pet, WorldPosition owner, bool ownerFlies, bool wantsOn)
{
    if (_pause > 0) _pause--;
    if (_held is null)
    {
        if (!ownerFlies || wantsOn || _pause > 0) return wantsOn;
        _held = Take(pet.Body, pet: true);
    }
    if (!_held.IsCompleted) return false;
    if (_held.Result is not { } lease) _pause = 60;      // refused: somebody rides it. Again in a while
    else if (FlyTo(lease, pet.Body, new WorldPosition(owner.X + 4, owner.Y, owner.Z), stay: ownerFlies && !wantsOn)) return false;
    _held = null;                                        // down and given back: Kiln.Pets walks it again
    return wantsOn;
}

// Asks for the creature. Null: somebody rides it, or it isn't yours to take.
private static async Task<ControlLeaseId?> Take(EntityRef creature, bool pet)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control")) return null;
    if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.landing")) return null;
    if (pet && !Capabilities.Is("creature_control.flight.ridden")) return null;
    var asked = CreatureControl.Acquire(creature, pet ? ControlRole.Ridden : ControlRole.PetFollow, CreatureControl.NewRequestId());
    if (!asked.Ok) return null;
    if ((await CreatureControl.WaitActive(asked.Lease, 5)).Ok) return asked.Lease;
    _ = CreatureControl.Release(asked.Lease);
    return null;
}

// Once every server step until it says false: up, over to the place, down on it, and given back.
private static bool FlyTo(ControlLeaseId lease, EntityRef creature, WorldPosition place, bool stay)
{
    if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control.flight")) return false;
    if (!Capabilities.Is("creature_control.flight.landing")) return false;
    if (CreatureControl.Inspect(lease) is not { CanDrive: true } now || World.Position(creature.Id) is not { } at)
    {
        _ = CreatureControl.Release(lease);   // it is gone, or somebody got on a creature of your own
        return false;
    }
    var way = new Vector3((float)(place.X - at.X), 0, (float)(place.Z - at.Z));
    var there = way.Length() < 3;
    var flight = CreatureControl.ReadFlight(now);
    if (flight.Phase == FlightPhase.LostAuthority || (flight.Phase == FlightPhase.Grounded && there && !stay))
    {
        _ = CreatureControl.Release(lease);   // it stands: now it may go. Or its flight is lost for good
        return false;
    }
    if (flight.Phase == FlightPhase.Grounded || flight.Result == FlightResult.NotStarted)
    {
        if (flight.TakeOff != FlightResult.Accepted) return true;   // not yet
        _ = CreatureControl.TakeOff(now, new FlightTakeOff { Style = TakeOffStyle.Running });
    }
    if (flight.Phase == FlightPhase.Landing) return true;           // it comes down by itself
    if (there && !stay && CreatureControl.Land(now).Ok) return true;
    // Straight there, slower the nearer it is. Where it can't land it waits above: give it another place.
    var up = Math.Clamp((float)(place.Y + Above - at.Y), -4, 6);
    var level = there ? Vector3.Zero : Vector3.Normalize(way) * MathF.Min(Fastest, way.Length());
    _ = CreatureControl.DriveFlightVelocity(now, new FlightVelocity(level + Vector3.UnitY * up, level));
    return true;
}
#line default
    }
}
