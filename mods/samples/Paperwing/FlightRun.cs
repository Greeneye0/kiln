// SPDX-License-Identifier: MIT
using Kiln;

namespace Paperwing;

// A continuation from a stopped hosted world cannot release the next flight or remove its body.
internal sealed class FlightSlot
{
    internal FlightRun? Current { get; private set; }

    internal FlightRun Begin()
    {
        if (Current != null) throw new CommandException("A Paperwing is already flying.");
        return Current = new FlightRun();
    }

    internal bool AttachBody(FlightRun run, EntityRef body)
    {
        if (Current != run) return false;
        run.Body = body;
        return true;
    }

    internal bool Finish(FlightRun run)
    {
        if (Current != run) return false;
        Current = null;
        return true;
    }
}

internal sealed class FlightRun
{
    internal EntityRef Caller;
    internal EntityRef Body;
    internal ControlLeaseId Lease;

    // Shutdown can arrive while the command is awaiting a release on the tick thread.
    internal ControlLeaseId TakeLease()
    {
        var lease = Lease;
        Lease = default;
        return lease;
    }

    // The variant's default unload tracking stores only an entity ID. We own serial-checked cleanup.
    internal static CreatureSpawnOptions SpawnOptions => new()
    {
        Flags = SpawnFlags.Transient, Tag = "paperwing", DespawnOnUnload = false,
    };

    internal bool SameGrant(ControlLeaseSnapshot granted, ControlLeaseSnapshot? current) =>
        granted.CanDrive && granted.Lease == Lease && granted.Body.Entity == Body.Id &&
        granted.RequestedRole == ControlRole.PetFollow && granted.EffectiveRole == ControlRole.PetFollow &&
        granted.TransitionSequence != 0 &&
        current is { CanDrive: true } && current.Lease == Lease && current.Body == granted.Body &&
        current.EffectiveRole == ControlRole.PetFollow && current.TransitionSequence == granted.TransitionSequence;

    internal static async Task TakeOff(Func<FlightState> start, Func<Task> nextTick)
    {
        // Component presence can precede grounded contact. Only retry the native readiness refusal.
        for (var attempt = 0; attempt < 180; ++attempt)
        {
            var state = start();
            if (state is { Result: FlightResult.Accepted, Phase: FlightPhase.TakingOff }) return;
            if (state is not { Result: FlightResult.NotReady, Phase: FlightPhase.Grounded })
                throw new CommandException($"Expected a ground takeoff, got {state.Phase} ({state.Result}).");
            await nextTick();
        }
        throw new CommandException("The Paperwing did not become ready for takeoff.");
    }

    internal static bool FollowedRoute(WorldPosition airborne, WorldPosition begin, WorldPosition turn, WorldPosition end)
    {
        var x1 = turn.X - begin.X;
        var z1 = turn.Z - begin.Z;
        var x2 = end.X - turn.X;
        var z2 = end.Z - turn.Z;
        // A single diagonal drift satisfies both axis tests. Require the second leg to turn toward +Z.
        var lengths = double.Hypot(x1, z1) * double.Hypot(x2, z2);
        return double.IsFinite(turn.Y) && double.IsFinite(end.Y) &&
            double.IsFinite(lengths) && double.IsFinite(begin.Y - airborne.Y) && begin.Y - airborne.Y >= 0.5 &&
            x1 >= 0.5 && z2 >= 0.5 && x1 * z2 - z1 * x2 > 0.1 * lengths;
    }
}
