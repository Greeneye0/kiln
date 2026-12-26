// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Text.Json;

namespace Kiln;

public static unsafe partial class ActorAnimations
{
    private static readonly ConcurrentDictionary<uint, byte> TimedSequences = new(); // by the sequence's id, for the life of the process

    /// <summary>Declares a one-shot animation of an actor during the mod's <see cref="Mod.OnBoot"/>. The state belongs to
    /// the actor's animation graph. Its transitions supply the blend. Duration is between 100 ms and one hour.
    /// The definition is usable after this boot generation commits and the game serves the sequence.</summary>
    [BootThreadOnly]
    public static bool DefineSequence(BootContext boot, string name, Guid state, TimeSpan duration) => Define(boot, name, state, duration, timed: false);

    /// <summary>Declares a one-shot animation as <see cref="DefineSequence"/> does, on the server's clock: every screen shows the
    /// same place in its clip, whenever it hears of it. With the same <see cref="AnimationStart"/> as a player's pose
    /// (<see cref="PlayFrom"/>, <see cref="PlayerAnimStates.RequestPoseFrom"/>) the two bodies are drawn from the same
    /// moment. The state has <c>"timed": true</c> in the creature's animations. After its last frame a clip that does not loop stays
    /// there until the sequence ends, so a duration longer than the clip holds it. Needs capability
    /// <c>anim.pose_numbers</c>; without it the clip stands at its first frame. Since 0.2.0-dev.33.28.</summary>
    /// <param name="boot">What the mod's OnBoot was given.</param>
    /// <param name="name">The sequence's name in this mod.</param>
    /// <param name="state">A state of the creature's graph that its animations declare as timed.</param>
    /// <param name="duration">How long the creature is in the state, from the step it takes the sequence up; 100 ms to one hour.</param>
    /// <returns>Whether it was declared.</returns>
    [BootThreadOnly]
    public static bool DefineTimedSequence(BootContext boot, string name, Guid state, TimeSpan duration) => Define(boot, name, state, duration, timed: true);

    private static bool Define(BootContext boot, string name, Guid state, TimeSpan duration, bool timed)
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
        if (!PlayerAnimNative.HasRuntime(table) || (timed && !PlayerAnimNative.HasPoses(table))) return false;
        var ticks = checked((uint)Math.Ceiling(duration.TotalSeconds * 60));
        var json = timed
            ? JsonSerializer.SerializeToUtf8Bytes(new { mod = boot.ModId, generation = boot.Generation, name, state, duration = ticks, timed })
            : JsonSerializer.SerializeToUtf8Bytes(new { mod = boot.ModId, generation = boot.Generation, name, state, duration = ticks });
        fixed (byte* p = json)
            if (table->DefineJson(new NativeStr { Ptr = p, Len = (nuint)json.Length }, null, 0, null) != 0) return false;
        if (timed) TimedSequences.TryAdd(PlayerAnimStates.IdOf(SequenceGuid(boot.ModId, name)), 0);
        return true;
    }

    /// <summary>Requests this mod's declared animation on the actor. A higher priority interrupts a lower one;
    /// equal priorities keep the earliest live request. Native actions keep precedence: a request waits while one runs, also one that
    /// begins in the same step before the sequence was ever shown, or while a
    /// ranged weapon is not put away, <see cref="AnimationLease.Reason"/> says so, and a looping action of the game's holds it
    /// for as long as it loops. A creature on the ground stands still while the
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
        var guid = SequenceGuid(owner.Info.Id, sequence);
        return Play(owner, actor, guid, priority, resume: false, StartOnly(guid));
    }

    /// <summary>Requests this mod's sequence as <see cref="Play"/> does, beginning at a moment of the server's clock: in a
    /// moment (<see cref="AnimationStart.In"/>), or some seconds in (<see cref="AnimationStart.Ago"/>). Give a player's pose
    /// the same start (<see cref="PlayerAnimStates.RequestPoseFrom"/>), and every screen draws the two from the same
    /// moment. The sequence has to be declared with <see cref="DefineTimedSequence"/>. Its duration counts from the
    /// step the creature takes it up, not from the start. Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature.</param>
    /// <param name="sequence">The sequence's name in this mod.</param>
    /// <param name="start">When it begins, or began; <c>default</c>: when it is played.</param>
    /// <param name="priority">As for <see cref="Play"/>.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest PlayFrom(EntityId actor, string sequence, AnimationStart start, int priority = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(sequence);
        var owner = Caller();
        if (actor.IsPlayer) return new(null, "a player's pose takes its start with PlayerAnimStates.RequestPoseFrom");
        var guid = SequenceGuid(owner.Info.Id, sequence);
        if (StartOnly(guid) is not { } inputs) return new(null, NoSequenceStart);
        if (start.At is { } at) inputs.BeginAt(at);
        return Play(owner, actor, guid, priority, resume: false, inputs);
    }

    private const string NoSequenceStart = "the sequence has no start on the server's clock: declare it with ActorAnimations.DefineTimedSequence";

    private static PoseInputs? StartOnly(Guid sequence) =>
        TimedSequences.ContainsKey(PlayerAnimStates.IdOf(sequence)) ? new PoseInputs([], timed: true) : null;

    private const string WaitsForTheGame = "the character is playing an action of the game's own; this starts when that ends";

    private static Guid SequenceGuid(string mod, string name) => PlayerAnimStates.GuidOf(mod, "actor-animation/" + name);

    private static AnimationRequest Play(ModContext owner, EntityId actor, Guid sequence, int priority, bool resume, PoseInputs? inputs = null)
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
            { Sequence = PlayerAnimStates.IdOf(sequence), Duration = duration, Resume = resume, Inputs = inputs });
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
        public bool HasInputs;  // this ticket was given its pose's inputs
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

        // Why a request waits is said anew in each step.
        foreach (var request in layers.Requests)
            if (request.Sequence != 0) request.Lease.Reason = null;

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
                    WaitOn(active.Request);  // an action of the game's comes first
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
            var forestalled = !active.Seen && (frame.Playing != 0 || frame.Pending.Id != 0);
            // The game began an action of its own in the step in which this one was queued: it was never shown, so it goes on
            // waiting like one asked while that action ran. Past its own length it may have run unseen (steps without a read).
            if (forestalled && elapsed < active.Request.Duration) WaitOn(active.Request);
            else
                Yield(active.Request, forestalled ? AnimationPlaybackStatus.Interrupted
                    : !active.Seen ? AnimationPlaybackStatus.Unavailable
                    : elapsed + 1 >= active.Request.Duration ? AnimationPlaybackStatus.Completed
                    : AnimationPlaybackStatus.Interrupted);
        }

        var next = Winner(layers, sequence: true);
        if (next is null) return;
        if (frame.Playing != 0) next.Lease.Reason = WaitsForTheGame;
        if (frame.Playing != 0 || frame.Pending.Id != 0) return;
        PlayerAnimNative.Ticket idle = default, queued;
        rc = table->SequenceChange(&target, next.Sequence, &idle, &queued);
        if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
            rc = table->SequenceChange(&target, next.Sequence, &idle, &queued);
        if (rc == 0) layers.Sequence = new(next, queued, clock);
        else if (rc != 105 && !Retry(rc)) End(next, AnimationPlaybackStatus.Unavailable);
    }

    private static void WaitOn(Request request)
    {
        if (Requests.ContainsKey(request.Lease)) request.Lease.Status = AnimationPlaybackStatus.Waiting;
    }

    private static void Yield(Request request, AnimationPlaybackStatus result)
    {
        if (!Requests.ContainsKey(request.Lease)) return;
        if (request.Resume && result != AnimationPlaybackStatus.Unavailable)
            request.Lease.Status = AnimationPlaybackStatus.Waiting;
        else End(request, result);
    }
}
