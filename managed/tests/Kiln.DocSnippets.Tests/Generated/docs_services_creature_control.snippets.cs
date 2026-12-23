// Made by tools/docs-site/snippets.py from docs/kiln/services/creature-control.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_creature_control_4
{
    using System.Numerics;
    public sealed partial class Snippet : Mod
    {
#line 409 "docs/kiln/services/creature-control.md"


private const float Above = 8, Fastest = 14;   // metres over the place, m/s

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
    if (CreatureControl.Inspect(lease) is not { CanDrive: true } now || World.Position(creature.Id) is not { } at) return false;
    var way = new Vector3((float)(place.X - at.X), 0, (float)(place.Z - at.Z));
    var there = way.Length() < 3;
    var flight = CreatureControl.ReadFlight(now);
    if (flight.Phase == FlightPhase.Grounded)
    {
        if (there && !stay)
        {
            _ = CreatureControl.Release(lease);
            return false;
        }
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
