// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace Paperwing;

public sealed partial class PaperwingMod : Mod
{
    private readonly FlightSlot _flights = new();

    public override void OnLoad()
    {
        Events.On<ServerStoppingEvent>(_ => { StopMount(); StopFlight(); });
        Context.Tick.Pre += StepMount;
    }

    [Command("paperwing", Description = "a temporary Paperwing: hover, momentum (both fly alone), ride, sky or off",
        Permission = CommandPermission.Admin)]
    private async Task Fly(CommandContext c, string mode = "hover")
    {
        if (mode is "ride" or "sky")
        {
            await Mount(c, sky: mode == "sky");
            return;
        }
        if (mode == "off")
        {
            if (_mount is null) throw new CommandException("There is no Paperwing mount.");
            StopMount();
            return;
        }
        if (mode is not ("hover" or "momentum")) throw new CommandException("Choose hover, momentum, ride, sky or off.");
        if (!Lifecycle.IsServerRunning || !World.Available || c.Source.Player.IsNone || World.Position(c.Source.Player) is not { } at)
            throw new CommandException("Stand beside a clear stretch of level ground.");
        if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control"))
            throw new CommandException("Control leases are unavailable.");
        if (!Capabilities.Is("creature_control.flight") || !Capabilities.Is("creature_control.flight.landing"))
            throw new CommandException("The sample requires both flight and controlled landing.");
        if (!Capabilities.Is("identity.entities") || !Capabilities.Is("spawn.world") || !Capabilities.Is("spawn.destroy"))
            throw new CommandException("The sample needs spawning, entity identity and destruction.");
        if (Blocks.Find("paperwing", Context.Info.Id) is not CreatureHandle { FlightStates: not null } creature)
            throw new CommandException("Cook the Paperwing body and its flight graph before running the sample.");

        var caller = EntityRef.Of(c.Source.Player);
        if (!caller.HasSerial) throw new CommandException("Your player identity is unavailable.");
        var run = _flights.Begin();
        run.Caller = caller;
        try
        {
            // A voxel hit is only a candidate. The controller checks the occupied volume again during descent.
            var origin = Floor(at with { X = at.X + 5, Y = at.Y + 2 });
            var spawn = origin with { Y = origin.Y + 0.1 };
            var space = Queries.CheckBodyPlacement(new BodyPlacementRequest(spawn, 2, 1.35, 2.7));
            if (space.Status != BodyPlacementStatus.Candidate)
                throw new CommandException($"Takeoff site unavailable ({space.Reason ?? space.Status.ToString()}).");
            var entity = await creature.Spawn(spawn, 0, FlightRun.SpawnOptions);
            var body = EntityRef.Of(entity);
            if (!_flights.AttachBody(run, body))
            {
                DestroyBody(body);
                throw new CommandException("The Paperwing flight was stopped during spawn.");
            }
            if (!Spawn.Available || Spawn.Inspect(entity)?.Template != creature.Guid)
                throw new CommandException("The spawned body could not be identified as Paperwing.");
            for (int tick = 0; tick < 180; ++tick)
            {
                RequireBody(run);
                if (World.Has(entity, "DynamicFlying") && World.Has(entity, "ActorInput") && World.Has(entity, "Velocity")) break;
                if (tick == 179) throw new CommandException("The native flying body did not initialize.");
                await Context.Scheduler.NextTick();
            }
            if (!Capabilities.Is("kiln.creature_control") || !Capabilities.Is("creature_control"))
                throw new CommandException("Control leases are no longer available.");
            var request = CreatureControl.Acquire(run.Body, ControlRole.PetFollow, CreatureControl.NewRequestId());
            if (!request.Ok) throw new CommandException(request.Reason ?? "Control was refused.");
            run.Lease = request.Lease;
            var active = await CreatureControl.WaitActive(run.Lease, 5);
            RequireBody(run);
            if (!active.Ok || active.State is not { } grant || !CreatureControl.Available ||
                !run.SameGrant(grant, CreatureControl.Inspect(run.Lease)))
                throw new CommandException(active.Reason ?? "The original flight grant is no longer active.");

            var limits = new FlightProfile(6, 4, 20, 20);
            await FlightRun.TakeOff(() =>
            {
                RequireBody(run);
                if (!Capabilities.Is("creature_control.flight")) throw new CommandException("Flight is no longer available.");
                return mode == "momentum"
                    ? CreatureControl.StartMomentumFlight(grant, limits, new FlightMomentum(2, 90))
                    : CreatureControl.StartFlight(grant, limits);
            }, async () => await Context.Scheduler.NextTick());
            await WaitFor(run, grant, FlightPhase.Airborne, 600);

            var airborne = Position(run);
            await Drive(run, grant, Vector3.UnitY, 32);
            var begin = Position(run);
            await Drive(run, grant, Vector3.UnitX, 45);
            var turn = Position(run);
            await Drive(run, grant, Vector3.UnitZ, 45);
            var end = Position(run);
            if (!FlightRun.FollowedRoute(airborne, begin, turn, end))
                throw new CommandException("The Paperwing did not climb and turn along the requested route.");
            if (!Capabilities.Is("creature_control.flight.landing"))
                throw new CommandException("Controlled landing is no longer available.");
            var landing = CreatureControl.LandFlight(grant, Floor(end));
            if (landing is not { Phase: FlightPhase.Landing, Result: FlightResult.Accepted })
                throw new CommandException($"Landing refused ({landing.Result}).");
            await WaitFor(run, grant, FlightPhase.Grounded, 2000);
            c.Reply($"Paperwing completed its {mode} flight and reached supported ground.");
        }
        catch (CommandException) when (_flights.Current != run || !CallerPresent(run))
        {
            // Sending a delayed chat error to this numeric player slot could reach a new visitor.
        }
        finally
        {
            try
            {
                if (_flights.Current == run && run.Lease != default && CreatureControl.Available)
                {
                    var release = await CreatureControl.Release(run.TakeLease());
                    if (!release.Ok) Log.Warn(release.Reason ?? "Paperwing lease cleanup was refused.");
                }
            }
            finally { RemoveBody(run); }
        }
    }

    private static bool CallerPresent(FlightRun run) =>
        Lifecycle.IsServerRunning && Capabilities.Is("identity.entities") && run.Caller.IsAlive;

    private void RequireBody(FlightRun run)
    {
        if (_flights.Current != run || !CallerPresent(run) || !run.Body.HasSerial || !run.Body.IsAlive)
            throw new CommandException("The Paperwing has left the world or lost its identity.");
    }

    private WorldPosition Position(FlightRun run)
    {
        RequireBody(run);
        return World.Position(run.Body) ?? throw new CommandException("The Paperwing position is unavailable.");
    }

    private static WorldPosition Floor(WorldPosition start)
    {
        if (!Capabilities.Is("queries.voxel_ray"))
            throw new CommandException("Surface queries are unavailable.");
        return Queries.RaycastVoxels(start, start with { Y = start.Y - 30 }) is { Ok: true, Hit: { } hit }
            ? hit.Position : throw new CommandException("No landing surface was found below the route.");
    }

    private async Task WaitFor(FlightRun run, ControlLeaseSnapshot grant, FlightPhase target, int ticks)
    {
        for (int step = 0; step < ticks; ++step)
        {
            RequireBody(run);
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

    private async Task Drive(FlightRun run, ControlLeaseSnapshot grant, Vector3 move, int ticks)
    {
        for (int step = 0; step < ticks; ++step)
        {
            RequireBody(run);
            if (!Capabilities.Is("creature_control.flight")) throw new CommandException("Flight is no longer available.");
            var look = move == Vector3.UnitY ? Vector3.UnitX : move;
            var result = CreatureControl.DriveFlight(grant, move, look);
            if (result != FlightResult.Accepted) throw new CommandException($"Flight input refused ({result}).");
            await Context.Scheduler.NextTick();
        }
    }

    public override void OnUnload()
    {
        StopMount();
        StopFlight();
    }

    private void StopFlight()
    {
        if (_flights.Current is not { } run) return;
        try
        {
            // Release revokes drive synchronously. No future tick is guaranteed during shutdown.
            if (Game.IsTickThread && run.Lease != default && CreatureControl.Available)
                _ = CreatureControl.Release(run.TakeLease());
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Log.Warn($"Paperwing shutdown release failed: {e.Message}");
        }
        finally { RemoveBody(run); }
    }

    private void RemoveBody(FlightRun run)
    {
        if (!_flights.Finish(run) || !run.Body.HasSerial) return;
        DestroyBody(run.Body);
    }

    private void DestroyBody(EntityRef body)
    {
        if (!body.HasSerial) return;
        try
        {
            if (Game.IsTickThread && Capabilities.Is("spawn.destroy") && Capabilities.Is("identity.entities"))
                _ = Spawn.DestroyIfAlive(body);
            else
                Log.Warn("Paperwing cleanup unavailable. The transient body may remain until world shutdown.");
        }
        catch (Exception e) when (e is KilnUnavailableException or SpawnException or InvalidOperationException)
        {
            Log.Warn($"Paperwing cleanup failed: {e.Message}");
        }
    }
}
