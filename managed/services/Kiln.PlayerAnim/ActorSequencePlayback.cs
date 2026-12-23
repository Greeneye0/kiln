// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

public static unsafe partial class ActorAnimations
{
    /// <summary>Declares a one-shot animation of an actor during the mod's <see cref="Mod.OnBoot"/>. The state belongs to
    /// the actor's animation graph. Its transitions supply the blend. Duration is between 100 ms and one hour.
    /// The definition is usable after this boot generation commits and the game serves the sequence.</summary>
    [BootThreadOnly]
    public static bool DefineSequence(BootContext boot, string name, Guid state, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(boot);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > 64 || name.Contains('/') || name.Contains('\0'))
            throw new ArgumentException("a sequence name is 1 to 64 characters without '/' or NUL", nameof(name));
        if (state == Guid.Empty) throw new ArgumentException("a declared animation state is required", nameof(state));
        if (duration < TimeSpan.FromMilliseconds(100) || duration > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(duration));
        if (boot != BootFrame.Current || !boot.Open || !boot.BootOn) return false;
        var table = PlayerAnimNative.Get();
        if (!PlayerAnimNative.HasRuntime(table)) return false;
        var ticks = checked((uint)Math.Ceiling(duration.TotalSeconds * 60));
        var json = JsonSerializer.SerializeToUtf8Bytes(new { mod = boot.ModId, generation = boot.Generation, name, state, duration = ticks });
        fixed (byte* p = json)
            return table->DefineJson(new NativeStr { Ptr = p, Len = (nuint)json.Length }, null, 0, null) == 0;
    }

    /// <summary>Requests this mod's declared animation on the actor. A higher priority interrupts a lower one;
    /// equal priorities keep the earliest live request. Native actions keep precedence. A creature on the ground stands still while the
    /// sequence plays; for a clip on one that keeps moving use <see cref="OverrideLocomotionStates"/>.
    /// On a creature, the body stands still on the ground for the whole clip, at a gallop too: while an action runs the game scales the body's
    /// movement by the action's own movement factors, and a sequence of a mod sets none. For a look that leaves the walking alone, show the state
    /// with <see cref="OverrideLocomotionStates"/> instead. In a flight that Kiln drives, the flight goes on. Stop a one-shot before you land a
    /// flying creature: the touchdown waits until it is over.
    /// To let a clip finish, do not release its lease: it ends by itself after the duration it was declared with
    /// (<see cref="AnimationPlaybackStatus.Completed"/>). <see cref="Release"/> cuts it off where it is, and the creature
    /// fades to the state it goes back to over that state's <c>blendIn</c>.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest Play(EntityId actor, string sequence, int priority = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(sequence);
        var owner = Caller();
        return Play(owner, actor, SequenceGuid(owner.Info.Id, sequence), priority, resume: false);
    }

    private static Guid SequenceGuid(string mod, string name) => PlayerAnimStates.GuidOf(mod, "actor-animation/" + name);

    private static AnimationRequest Play(ModContext owner, EntityId actor, Guid sequence, int priority, bool resume)
    {
        var table = PlayerAnimNative.Get();
        if (!PlayerAnimNative.HasRuntime(table)) return new(null, "animation runtime is unavailable");
        var bytes = sequence.ToByteArray();
        uint duration;
        int rc;
        fixed (byte* p = bytes) rc = table->SequenceAsset(p, &duration);
        if (rc == 2) return new(null, "the animation sequence is absent from this boot generation");
        if (rc != 0) return new(null, RuntimeReason(rc));
        PlayerAnimNative.Target target;
        rc = table->Capture(actor.Value, &target);
        if (rc != 0) return new(null, CaptureReason(actor, rc));
        PlayerAnimNative.Frame frame;
        rc = table->SequenceFrame(&target, &frame);
        if (rc != 0) return new(null, RuntimeReason(rc));
        if (frame.Dead != 0) return new(null, "the actor is dead");
        return Add(new Request(owner, target, priority)
            { Sequence = PlayerAnimStates.IdOf(sequence), Duration = duration, Resume = resume });
    }

    private sealed class ActiveSequence(Request request, PlayerAnimNative.Ticket ticket, uint clock,
        Request? previousRequest = null, PlayerAnimNative.Ticket previousTicket = default)
    {
        public readonly Request Request = request;
        public readonly PlayerAnimNative.Ticket Ticket = ticket;
        public Request? PreviousRequest = previousRequest;
        public PlayerAnimNative.Ticket PreviousTicket = previousTicket;
        public readonly uint Clock = clock;
        public bool Seen;
    }

    private static void SettlePrevious(PlayerAnimNative.Table* table, ActorLayers layers, ref PlayerAnimNative.Target target,
        Request previousRequest, PlayerAnimNative.Ticket previousTicket, uint clock)
    {
        var winner = Winner(layers, sequence: true);
        if (winner == previousRequest)
        {
            previousRequest.Lease.Status = AnimationPlaybackStatus.Playing;
            layers.Sequence = new(previousRequest, previousTicket, clock) { Seen = true };
            return;
        }
        var currentTarget = target;
        if (winner is not null)
        {
            PlayerAnimNative.Ticket replaced;
            var rc = table->SequenceChange(&currentTarget, winner.Sequence, &previousTicket, &replaced);
            if (rc == StaleTarget && TryRefreshTarget(table, layers, ref currentTarget, ref rc))
                rc = table->SequenceChange(&currentTarget, winner.Sequence, &previousTicket, &replaced);
            target = currentTarget;
            if (rc == 0)
            {
                Yield(previousRequest, AnimationPlaybackStatus.Interrupted);
                layers.Sequence = new(winner, replaced, clock, previousRequest, previousTicket);
                return;
            }
            if (rc != 105 && !Retry(rc)) End(winner, AnimationPlaybackStatus.Unavailable);
            layers.Sequence = new(previousRequest, previousTicket, clock) { Seen = true };
            return;
        }

        PlayerAnimNative.Ticket ignored;
        var stopRc = table->SequenceChange(&currentTarget, 0, &previousTicket, &ignored);
        if (stopRc == StaleTarget && TryRefreshTarget(table, layers, ref currentTarget, ref stopRc))
            stopRc = table->SequenceChange(&currentTarget, 0, &previousTicket, &ignored);
        target = currentTarget;
        if (stopRc == 0) Yield(previousRequest, AnimationPlaybackStatus.Interrupted);
        // A queued stop can be dropped before actor_animation consumes it. Keep watching
        // the old ticket until the same spawn actually leaves the pose.
        layers.Sequence = new(previousRequest, previousTicket, clock) { Seen = true };
    }

    private static void TickSequence(PlayerAnimNative.Table* table, ActorLayers layers, uint clock)
    {
        if (layers.Sequence is null && Winner(layers, sequence: true) is null) return;
        var target = layers.Target;
        PlayerAnimNative.Frame frame;
        var rc = table->SequenceFrame(&target, &frame);
        if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
            rc = table->SequenceFrame(&target, &frame);
        if (Retry(rc)) return;
        if (rc != 0 || frame.Dead != 0)
        {
            foreach (var request in layers.Requests.Where(r => r.Sequence != 0).ToArray())
                End(request, AnimationPlaybackStatus.Unavailable);
            layers.Sequence = null;
            return;
        }

        var active = layers.Sequence;
        if (active is not null)
        {
            var ownsActive = frame.Playing != 0 && frame.Active == active.Ticket;
            var ownsPending = frame.Pending == active.Ticket;
            if (ownsActive)
            {
                active.PreviousRequest = null;
                active.PreviousTicket = default;
            }
            if (ownsActive || ownsPending)
            {
                active.Seen |= ownsActive;
                var winner = Winner(layers, sequence: true);
                if (winner == active.Request)
                {
                    active.Request.Lease.Status = active.Seen ? AnimationPlaybackStatus.Playing : AnimationPlaybackStatus.Waiting;
                    return;
                }

                // Wait for a stop or another native input to be consumed before touching this ticket again.
                if (!ownsPending && frame.Pending.Id != 0) return;
                var owned = active.Ticket;
                if (winner is not null && ownsActive && !ownsPending)
                {
                    PlayerAnimNative.Ticket replaced;
                    rc = table->SequenceChange(&target, winner.Sequence, &owned, &replaced);
                    if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
                        rc = table->SequenceChange(&target, winner.Sequence, &owned, &replaced);
                    if (rc == 0)
                    {
                        Yield(active.Request, AnimationPlaybackStatus.Interrupted);
                        layers.Sequence = new(winner, replaced, clock, active.Request, owned);
                        return;
                    }
                    if (rc != 105 && !Retry(rc)) End(winner, AnimationPlaybackStatus.Unavailable);
                    return;
                }

                PlayerAnimNative.Ticket ignored;
                rc = table->SequenceChange(&target, 0, &owned, &ignored);
                if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
                    rc = table->SequenceChange(&target, 0, &owned, &ignored);
                if (rc != 0) return; // a native trigger has priority, check again after its step
                Yield(active.Request, AnimationPlaybackStatus.Interrupted);
                if (!ownsActive && active.PreviousRequest is { } prevReq && active.PreviousTicket.Id != 0 &&
                    frame.Playing != 0 && frame.Active == active.PreviousTicket)
                {
                    SettlePrevious(table, layers, ref target, prevReq, active.PreviousTicket, clock);
                    return;
                }
                // Cancelling an unconsumed start is final. A stop of an active pose still
                // needs confirmation on the next frame, even after its lease was released.
                if (!ownsActive) layers.Sequence = null;
                return;
            }

            if (!active.Seen && active.PreviousRequest is { } droppedPrevReq && active.PreviousTicket.Id != 0 &&
                frame.Playing != 0 && frame.Active == active.PreviousTicket)
            {
                if (frame.Pending.Id != 0)
                {
                    Yield(active.Request, AnimationPlaybackStatus.Interrupted);
                    layers.Sequence = new(droppedPrevReq, active.PreviousTicket, clock) { Seen = true };
                }
                else
                {
                    Yield(active.Request, AnimationPlaybackStatus.Unavailable);
                    SettlePrevious(table, layers, ref target, droppedPrevReq, active.PreviousTicket, clock);
                }
                return;
            }

            layers.Sequence = null;
            var elapsed = unchecked(clock - active.Clock);
            var terminal = !active.Seen
                ? (frame.Playing != 0 || frame.Pending.Id != 0
                    ? AnimationPlaybackStatus.Interrupted
                    : AnimationPlaybackStatus.Unavailable)
                : elapsed + 1 >= active.Request.Duration ? AnimationPlaybackStatus.Completed
                : AnimationPlaybackStatus.Interrupted;
            Yield(active.Request, terminal);
        }

        var next = Winner(layers, sequence: true);
        if (next is null || frame.Playing != 0 || frame.Pending.Id != 0) return;
        PlayerAnimNative.Ticket idle = default, queued;
        rc = table->SequenceChange(&target, next.Sequence, &idle, &queued);
        if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
            rc = table->SequenceChange(&target, next.Sequence, &idle, &queued);
        if (rc == 0) layers.Sequence = new(next, queued, clock);
        else if (rc != 105 && !Retry(rc)) End(next, AnimationPlaybackStatus.Unavailable);
    }

    private static void Yield(Request request, AnimationPlaybackStatus result)
    {
        if (!Requests.ContainsKey(request.Lease)) return;
        if (request.Resume && result != AnimationPlaybackStatus.Unavailable)
            request.Lease.Status = AnimationPlaybackStatus.Waiting;
        else End(request, result);
    }
}
