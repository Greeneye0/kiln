// SPDX-License-Identifier: MIT
// Package 3: GamePetWorld's bodies under kiln.creature_control (PetControl). A new body is bound and prepared under a
// PetStay lease at its spawn; it is ready only once its final base lease is Active. Retiring a body quarantines it first
// (every lease, a rider's too, loses authority at once and its root is denied), lets a rider's emergency detach take two
// steps, then destroys it; the broker retires its rows when it sees the body gone.
namespace Kiln;

internal sealed partial class GamePetWorld
{
    internal const ulong RiderSteps = 2;

    private static BodyTag Tag(PetBody b) => (BodyTag)b.Tag!;

    private partial bool Attach(PetBody body, PetBodyRequest request, out string? reason)
    {
        var control = PetControl.Prepare(body.Entity, out reason, request.Pet);
        if (control is null) return false;
        Tag(body).Control = control;
        // the native guard row in the same tick as the spawn: the body is never one step unguarded
        if (!NativeBind(body, request, control.Key, out reason))
        {
            control.Release();
            return false;
        }
        return true;
    }

    /// <summary>The body is ready for gameplay, as the broker's lease entry waits for it (the actor's readiness bit, which
    /// the game sets near players). Where kiln.creatures cannot say, it counts as ready and the broker decides.</summary>
    internal static bool BodyReady(EntityId body)
    {
        try
        {
            if (Creatures.Status is not { ReadyBit: true }) return true;
            return Creatures.Of(body).Inspect()?.Ready ?? true;   // gone: the lease's refusal says so
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { return true; }
    }

    private partial PetBodyPoll ControlPoll(PetBody body, out string? reason)
    {
        reason = null;
        var tag = Tag(body);
        if (tag.Control is not { } c) return PetBodyPoll.Ready;
        try { return c.PollPreparation(PetControl.FollowRole(tag.Request.Definition), out reason); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            reason = $"ControlUnavailable: {e.Message}";
            return PetBodyPoll.Failed;
        }
    }

    private partial string? ControlLost(PetBody body)
    {
        var tag = Tag(body);
        if (tag.Control is not { } c || tag.Quarantined) return null;
        try
        {
            foreach (var (before, after) in c.Changes())
                PetsRuntime.Enqueue(new PetControlChangedEvent(tag.Request.Pet, tag.Request.Owner, before, after));
            return c.Lost();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return $"ControlUnavailable: {e.Message}";
        }
    }

    private partial bool ActivateBody(PetBody body, out string? reason)
    {
        reason = null;
        var tag = Tag(body);
        if (tag.Control is { Prepared: false }) return false;
        if (!NativeActivate(body, out reason)) return false;
        // a brain pet: its creature block's brain writes under the pet's base lease from now (PetMovementMode.Brain)
        if (tag.Request.Definition.Movement.Mode == PetMovementMode.Brain && tag.Control is { } c && tag.Request.Creature.Variant is { } variant)
        {
            if (PetsRuntime.Brains is not { } brains)
            {
                reason = "BrainUnavailable: no creature brain host (Kiln.Blocks) for this brain pet";
                return false;
            }
            try { PetsRuntime.As(PetsRuntime.DefiningMod(tag.Request.Definition.Id), () => brains.Start(body.Entity.Id, variant, c.Base)); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException or NotSupportedException)
            {
                reason = $"BrainUnavailable: the creature's brain did not start ({e.Message})";
                return false;
            }
            tag.BrainStarted = true;
        }
        return true;
    }

    private partial bool SetOrder(PetBody body, PetOrder order, EntityRef target, out string? reason)
    {
        var tag = Tag(body);
        reason = null;
        if (tag.Control is not { } c) return true;
        if (tag.Request.Definition.Movement.Mode == PetMovementMode.Brain)
        {
            // a brain pet's orders move no lease: its brain reads them (NpcControl.Pet) and decides
            c.Noted(order);
            return true;
        }
        return c.SetOrder(order, PetControl.FollowRole(tag.Request.Definition), out reason);
    }

    public PetOrderState OrderState(PetBody body) =>
        Tag(body) is { Control: { } c, Quarantined: false } ? c.OrderState : PetOrderState.None;   // quarantined: on its way out

    private partial bool Detach(PetBody body, PetChangeCause cause)
    {
        var tag = Tag(body);
        if (tag.BrainStarted)
        {
            // the brain stops first and writes nothing from now (the pet's lease stays ours to quarantine)
            tag.BrainStarted = false;
            try { PetsRuntime.Brains?.Stop(body.Entity.Id); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: body {body}: its brain did not stop cleanly: {e.Message}");
            }
        }
        if (tag.Control is not { } c) return true;
        if (!tag.Quarantined)
        {
            ControlRole effective;
            try { effective = c.Effective; }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { effective = ControlRole.None; }
            tag.Quarantined = true;
            tag.QuarantinedAt = Step;
            if (!c.Quarantine(PetControl.CauseOf(cause)))
            {
                // the broker no longer has the body (its world ended, or it was never bound): nothing to hand over
                return true;
            }
            // a rider gets two steps to get off (19d §4.3 handshake: emergency detach), then the body goes regardless
            if (effective == ControlRole.Ridden) return false;
            return true;
        }
        return Step >= tag.QuarantinedAt + RiderSteps;
    }

    private partial void Retired(PetBody body) => NativeRetire(body);
}
