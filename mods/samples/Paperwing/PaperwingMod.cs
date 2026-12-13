// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace Paperwing;

public sealed class PaperwingMod : Mod
{
    private bool _busy;
    private EntityRef _body;

    [Command("paperwing", Description = "fly a temporary Paperwing in hover or momentum mode", Permission = CommandPermission.Admin)]
    private async Task Fly(CommandContext c, string mode = "hover")
    {
        if (_busy) throw new CommandException("A Paperwing is already flying.");
        if (mode is not ("hover" or "momentum")) throw new CommandException("Choose hover or momentum.");
        if (c.Source.Player.IsNone || World.Position(c.Source.Player) is not { } at)
            throw new CommandException("Stand beside a clear stretch of level ground.");
        if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control"))
            throw new CommandException("Control leases are unavailable.");
        if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.landing"))
            throw new CommandException("The sample requires both flight and controlled landing.");
        if (!Capabilities.Is("identity.entities") || !Capabilities.Is("spawn.world") || !Capabilities.Is("spawn.destroy"))
            throw new CommandException("The sample needs spawning, entity identity and destruction.");
        if (Blocks.Find("paperwing", Context.Info.Id) is not CreatureHandle { FlightStates: not null } creature)
            throw new CommandException("Cook the Paperwing body and its flight graph before running the sample.");

        _busy = true;
        ControlLeaseId lease = default;
        try
        {
            // A voxel hit is only a candidate. The controller checks the occupied volume again during descent.
            var origin = Floor(at with { X = at.X + 5, Y = at.Y + 2 });
            var spawn = origin with { Y = origin.Y + 0.1 };
            var space = Queries.CheckBodyPlacement(new BodyPlacementRequest(spawn, 2, 1.35, 2.7));
            if (space.Status != BodyPlacementStatus.Candidate)
                throw new CommandException($"Takeoff site unavailable ({space.Reason ?? space.Status.ToString()}).");
            var entity = await creature.Spawn(spawn, 0,
                new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = "paperwing" });
            _body = EntityRef.Of(entity);
            if (!_body.HasSerial) throw new CommandException("The Paperwing has no verified identity.");
            for (int tick = 0; tick < 180; ++tick)
            {
                if (!_body.IsAlive) throw new CommandException("The Paperwing has left the world.");
                if (World.Has(entity, "DynamicFlying") && World.Has(entity, "ActorInput") && World.Has(entity, "Velocity")) break;
                if (tick == 179) throw new CommandException("The native flying body did not initialize.");
                await Context.Scheduler.NextTick();
            }
            var request = CreatureControl.Acquire(_body, ControlRole.PetFollow, CreatureControl.NewRequestId());
            if (!request.Ok) throw new CommandException(request.Reason ?? "Control was refused.");
            lease = request.Lease;
            var active = await CreatureControl.WaitActive(lease, 5);
            if (!active.Ok || CreatureControl.Inspect(lease) is not { CanDrive: true } grant)
                throw new CommandException(active.Reason ?? "The lease did not become active.");

            var limits = new FlightProfile(6, 4, 20, 20);
            var start = mode == "momentum"
                ? CreatureControl.StartMomentumFlight(grant, limits, new FlightMomentum(2, 90))
                : CreatureControl.StartFlight(grant, limits);
            if (start.Result != FlightResult.Accepted) throw new CommandException($"Takeoff refused ({start.Result}).");
            await WaitFor(grant, FlightPhase.Airborne, 600);

            await Drive(grant, Vector3.UnitY, 32);
            var begin = Position();
            await Drive(grant, Vector3.UnitX, 45);
            var turn = Position();
            await Drive(grant, Vector3.UnitZ, 45);
            var end = Position();
            if (turn.X - begin.X < 0.5 || end.Z - turn.Z < 0.5)
                throw new CommandException("The body did not follow both legs of the route.");
            if (!Capabilities.Is("creature_control.flight.landing"))
                throw new CommandException("Controlled landing is no longer available.");
            var landing = CreatureControl.LandFlight(grant, Floor(end));
            if (landing is not { Phase: FlightPhase.Landing, Result: FlightResult.Accepted })
                throw new CommandException($"Landing refused ({landing.Result}).");
            await WaitFor(grant, FlightPhase.Grounded, 2000);
            c.Reply($"Paperwing completed its {mode} flight and reached supported ground.");
        }
        finally
        {
            try
            {
                if (lease != default && CreatureControl.Available)
                {
                    var release = await CreatureControl.Release(lease);
                    if (!release.Ok) Log.Warn(release.Reason ?? "Paperwing lease cleanup was refused.");
                }
            }
            finally { RemoveBody(); }
        }
    }

    private WorldPosition Position() =>
        _body.IsAlive && World.Position(_body) is { } at ? at : throw new CommandException("The Paperwing has left the world.");

    private static WorldPosition Floor(WorldPosition start)
    {
        if (!Capabilities.Is("queries.voxel_ray"))
            throw new CommandException("Surface queries are unavailable.");
        return Queries.RaycastVoxels(start, start with { Y = start.Y - 30 }) is { Ok: true, Hit: { } hit }
            ? hit.Position : throw new CommandException("No landing surface was found below the route.");
    }

    private async Task WaitFor(ControlLeaseSnapshot grant, FlightPhase target, int ticks)
    {
        for (int step = 0; step < ticks; ++step)
        {
            if (!Capabilities.Is("creature_control.flight")) throw new CommandException("Flight is no longer available.");
            var state = CreatureControl.InspectFlight(grant);
            if (state.Result == FlightResult.Accepted && state.Phase == target &&
                (target == FlightPhase.Grounded || state.ClearanceMetres != null)) return;
            if (state.Phase is FlightPhase.TimedOut or FlightPhase.LostAuthority ||
                state.Result is not (FlightResult.Accepted or FlightResult.NotReady))
                throw new CommandException($"Flight stopped ({state.Phase}, {state.Result}).");
            await Context.Scheduler.NextTick();
        }
        throw new CommandException($"The controller did not confirm {target} in time.");
    }

    private async Task Drive(ControlLeaseSnapshot grant, Vector3 move, int ticks)
    {
        for (int step = 0; step < ticks; ++step)
        {
            if (!Capabilities.Is("creature_control.flight")) throw new CommandException("Flight is no longer available.");
            var look = move == Vector3.UnitY ? Vector3.UnitX : move;
            var result = CreatureControl.DriveFlight(grant, move, look);
            if (result != FlightResult.Accepted) throw new CommandException($"Flight input refused ({result}).");
            await Context.Scheduler.NextTick();
        }
    }

    public override void OnUnload() => RemoveBody();

    private void RemoveBody()
    {
        var body = _body;
        _body = default;
        _busy = false;
        if (body.HasSerial && Capabilities.Is("spawn.destroy") && Capabilities.Is("identity.entities"))
            Spawn.DestroyIfAlive(body);
    }
}
