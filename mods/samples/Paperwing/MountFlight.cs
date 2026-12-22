// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace Paperwing;

// The Paperwing as a mount. Kiln's ride seat does the hard part: it holds the creature and the rider, steers it on the ground,
// keeps the rider safe and ends cleanly. The mod only says when to take off, where to fly, what that looks like and when to land.
//
//   /paperwing ride   you steer. Sprint and Jump take off at a run; look where you want to go; Jump lands (at a run when there
//                     is speed to run off); Sneak and Jump lets go of the creature in the air; hold Sneak on the ground to get off.
//   /paperwing sky    takes you 80 m up and hovers there with nothing to steer, then asks the game to save the world.
//   /paperwing off    takes the mount away.
public sealed partial class PaperwingMod
{
    // A seat has to be above the creature's movement collider (1.45 m high here): a rider inside it can stop the climb.
    private static readonly AttachmentOffset Saddle = new(new Vector3(0, 1.7f, 0.08f), Quaternion.Identity);
    private const float SkyHeight = 80;
    private MountRun? _mount;

    private sealed class MountRun
    {
        internal required CreatureHandle Creature;
        internal required EntityRef Body;
        internal required EntityId Rider;
        internal required PlayerInputSession Input;
        internal required bool Sky;
        internal required double GroundY;
        internal RideSessionId Ride;
        internal Vector3 Way;
        internal ulong Jumped;
        internal TimeSpan Sneaked;
        internal AnimationLease? Look;
        internal uint? Shown;
        internal bool AtTop;
    }

    private static void Require(string capability)
    {
        if (!Capabilities.Is(capability))
            throw new CommandException(Capabilities.Why(capability) ?? $"{capability} is not available here.");
    }

    private async Task Mount(CommandContext c, bool sky)
    {
        if (_mount != null) throw new CommandException("The Paperwing mount is taken. /paperwing off takes it away.");
        var player = c.Source.Player;
        if (!Lifecycle.IsServerRunning || !World.Available || player.IsNone || World.Position(player) is not { } at)
            throw new CommandException("Stand beside a clear stretch of level ground.");
        Require("creature_control.flight.ridden");
        Require("creature_control.flight.landing");
        Require("identity.entities");
        Require("spawn.world");
        Require("spawn.destroy");
        if (sky) Require("kiln.saves");
        if (Blocks.Find("paperwing-mount", Context.Info.Id) is not CreatureHandle { FlightStates: not null } creature)
            throw new CommandException("Cook the Paperwing body and its flight graph before running the sample.");
        if (PlayerStates.InputSessionOf(player) is not { } input)
            throw new CommandException("Your input can't be read here.");

        var floor = Floor(at with { X = at.X + 3, Y = at.Y + 2 });
        var entity = await creature.Spawn(floor with { Y = floor.Y + 0.1 }, 0,
            new CreatureSpawnOptions { Flags = SpawnFlags.Transient, Tag = "paperwing-mount", DespawnOnUnload = false });
        var run = new MountRun
        {
            Creature = creature, Body = EntityRef.Of(entity), Rider = player, Input = input, Sky = sky, GroundY = floor.Y,
        };
        if (_mount != null)
        {
            DestroyBody(run.Body);
            throw new CommandException("The Paperwing mount is taken.");
        }
        _mount = run;
        try
        {
            await Board(run, entity);
        }
        catch
        {
            RemoveMount(run);
            throw;
        }
        c.Reply(sky
            ? "Going up. Sneak and Jump lets go, if you want out."
            : "Run, then Sprint and Jump to take off. Look where you want to go. Jump lands.");
    }

    // A new body needs a few steps until it can carry anyone.
    private async Task Board(MountRun run, EntityId entity)
    {
        for (var tick = 0; tick < 180; tick++)
        {
            if (_mount != run || !run.Body.IsAlive) throw new CommandException("The Paperwing has left the world.");
            if (World.Has(entity, "DynamicFlying") && World.Has(entity, "ActorInput") && World.Has(entity, "Velocity") &&
                Attachments.Capture(run.Body) is { } body)
            {
                var ride = RideSeats.Board(new RideSeat(body, Saddle, BoardingRange: 8, InheritScale: true), run.Rider);
                if (ride.Status != RideStatus.Refused)
                {
                    run.Ride = ride.Id;
                    return;
                }
                if (ride.Reason != RideReason.Stale) throw new CommandException($"No ride: {ride.Reason}.");
            }
            await Context.Scheduler.NextTick();
        }
        throw new CommandException("The Paperwing did not get ready.");
    }

    private void StepMount(in TickInfo tick)
    {
        if (_mount is not { } run || run.Ride == default) return;
        var ride = RideSeats.Inspect(run.Ride);
        if (ride.Status is RideStatus.Ended or RideStatus.Refused)
        {
            RemoveMount(run);
            return;
        }
        if (ride.Status != RideStatus.Active || CreatureControl.Inspect(ride.Lease) is not { CanDrive: true } lease) return;

        var input = PlayerStates.InputOf(run.Input);
        // One press counts once: the same sample can be read in more than one step.
        var jump = (input.Pressed & PlayerInputButtons.Jump) != 0 && input.SampleStep > run.Jumped;
        if (jump) run.Jumped = input.SampleStep;
        var sneak = (input.Held & PlayerInputButtons.Sneak) != 0;
        var now = RideSeats.ReadFlight(run.Ride);
        var flying = now.Phase is FlightPhase.TakingOff or FlightPhase.Airborne or FlightPhase.Landing;

        // The way out when a landing isn't possible: let go in the air. Kiln keeps the fall from hurting.
        if (flying && sneak && jump)
        {
            RideSeats.End(run.Ride, RideExit.SafeFall);
            return;
        }
        if (run.Sky) Rise(run, lease, now);
        else if (now.Phase == FlightPhase.Grounded) OnGround(run, lease, input, now, jump, sneak ? tick.ClockDeltaTime : null);
        else if (flying) InTheAir(run, lease, input, now, jump, (float)tick.ClockDeltaTime.TotalSeconds);
    }

    // Kiln's seat walks and runs the creature here; the mod takes off and lets the rider off.
    private void OnGround(MountRun run, ControlLeaseSnapshot lease, in PlayerInputSample input, in FlightReading now, bool jump,
        TimeSpan? sneaking)
    {
        Show(run, null);  // the graph's own idle and walking states
        if (jump && (input.Held & PlayerInputButtons.Sprint) != 0)
        {
            if (now.TakeOff != FlightResult.Accepted) return;
            run.Way = Glide.Launch(now.Velocity, input.Look);
            var state = RideSeats.TakeOff(run.Ride, new FlightTakeOff { Mode = FlightMode.Momentum, Style = TakeOffStyle.Running });
            // A velocity order counts from this step on, so the run goes over into flight without a dip.
            if (state.Result == FlightResult.Accepted) CreatureControl.DriveFlight(lease, new FlightVelocity(run.Way, run.Way));
        }
        run.Sneaked = sneaking is { } step ? run.Sneaked + step : TimeSpan.Zero;
        if (run.Sneaked > TimeSpan.FromSeconds(1)) RideSeats.End(run.Ride);
    }

    private void InTheAir(MountRun run, ControlLeaseSnapshot lease, in PlayerInputSample input, in FlightReading now, bool jump,
        float seconds)
    {
        // A landing flies itself down.
        if (now.Phase == FlightPhase.Landing) return;
        if (jump)
        {
            Land(run, now);
            return;
        }
        run.Way = Glide.Next(run.Way, input.Look, seconds);
        CreatureControl.DriveFlight(lease, new FlightVelocity(run.Way, run.Way));
        Show(run, Glide.Look(run.Way));
    }

    private void Land(MountRun run, in FlightReading now)
    {
        var level = new Vector2(now.Velocity.X, now.Velocity.Z).Length();
        var check = RideSeats.Land(run.Ride, new FlightLanding { Style = Glide.LandingFor(level) });
        if (!check.Ok) Chat.Tell(run.Rider, $"Can't land here: {check.Reason}. Sneak and Jump lets you go instead.");
    }

    private void Rise(MountRun run, ControlLeaseSnapshot lease, in FlightReading now)
    {
        if (now.Phase == FlightPhase.Grounded)
        {
            if (now.TakeOff == FlightResult.Accepted) RideSeats.TakeOff(run.Ride);
            return;
        }
        if (now.Phase != FlightPhase.Airborne || run.AtTop || World.Position(run.Body) is not { } at) return;
        if (at.Y - run.GroundY < SkyHeight)
        {
            CreatureControl.DriveFlight(lease, new FlightVelocity(new Vector3(0, 6, 0), Vector3.Zero));
            Show(run, "Flap");
            return;
        }
        run.AtTop = true;  // no more orders: hover holds it here
        Show(run, "Hover");
        _ = SaveAtTop(run);
    }

    private async Task SaveAtTop(MountRun run)
    {
        var save = await Saves.Request();
        Chat.Tell(run.Rider, save.Ok
            ? "Hovering 80 m up. The world is saved."
            : $"Hovering 80 m up. The world was not saved: {save.Error}");
    }

    // With "looks": "mod" the graph plays its idle and moving states, in the air too, until the mod overrides them.
    private void Show(MountRun run, string? state)
    {
        uint? id = state is null ? null : run.Creature.States[state];
        if (id == run.Shown) return;
        if (run.Look is { } look)
        {
            if (ActorAnimations.SetLocomotionStates(look, id, id)) run.Shown = id;
        }
        // Idle and moving get the same state: below 0.01 m/s across counts as idle, in a straight climb too.
        else if (id is { } first && ActorAnimations.OverrideLocomotionStates(run.Body.Id, first, first, priority: 5).Lease is { } made)
        {
            run.Look = made;
            run.Shown = id;
        }
    }

    private void RemoveMount(MountRun run)
    {
        if (_mount != run) return;
        _mount = null;
        if (run.Look is { } look && Game.IsTickThread) ActorAnimations.Release(look);
        DestroyBody(run.Body);  // a rider still in the saddle is let go without fall damage
    }

    private void StopMount()
    {
        if (_mount is { } run) RemoveMount(run);
    }
}
