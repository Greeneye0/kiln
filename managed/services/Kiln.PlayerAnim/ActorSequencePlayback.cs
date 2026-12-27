// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Text.Json;

namespace Kiln;

/// <summary>A part of an existing timed creature clip. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="Clip">The joint animation GUID used by this state. Kiln reads its length at boot.</param>
/// <param name="From">First second in the clip, by default its beginning. Higher than To plays backwards.</param>
/// <param name="To">Last second, or null, the default, for the end of the clip. The end is also used for seconds beyond it.</param>
/// <param name="Speed">Clip seconds per second, finite and positive.</param>
/// <param name="Loop">Repeat the part until the sequence ends. Otherwise hold To.</param>
public readonly record struct AnimationClipPart(Guid Clip, float From = 0, float? To = null, float Speed = 1, bool Loop = false);

/// <summary>An actor sequence a mod declared with <see cref="ActorAnimations.DefineSequence"/> or
/// <see cref="ActorAnimations.DefineTimedSequence"/>, as
/// <see cref="ActorAnimations.FindSequence"/> reads it back: the declaration in the terms it took, and whether the game
/// serves the sequence. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
[AnyThread]
public sealed record ActorSequenceInfo
{
    /// <summary>The declaring mod's id (the <see cref="BootContext"/>'s mod).</summary>
    public required string Mod { get; init; }

    /// <summary>The sequence's name, as declared: what <see cref="ActorAnimations.Play"/> takes.</summary>
    public required string Name { get; init; }

    /// <summary>The actor's animation state it plays, as declared.</summary>
    public Guid State { get; init; }

    /// <summary>How long it plays, as declared. The game runs it for whole 60 Hz ticks, rounded up (101 ms runs 7 ticks,
    /// about 117 ms).</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Declared with <see cref="ActorAnimations.DefineTimedSequence"/>: it runs on the server's clock and can begin
    /// at a moment of it (<see cref="ActorAnimations.PlayFrom"/>).</summary>
    public bool Timed { get; init; }

    /// <summary>The part as declared with <see cref="ActorAnimations.DefineSequencePart"/>, before fitting it to the clip.
    /// Null for an ordinary sequence. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public AnimationClipPart? Part { get; init; }

    /// <summary>True: the game serves the sequence in the running server world, so <see cref="ActorAnimations.Play"/> can
    /// request it. False: it does not (<see cref="Reason"/> says why, in the words <see cref="ActorAnimations.Play"/>
    /// refuses with). Null: Kiln cannot ask here: the game's answer is read on the authoritative server tick, outside a
    /// world program, while a server world runs; on a client, on another thread and before the world runs it is
    /// null.</summary>
    public bool? Served { get; init; }

    /// <summary>Null when served; otherwise why it is not served, or why Kiln cannot ask here.</summary>
    public string? Reason { get; init; }

    /// <summary>A readable name made from <see cref="Name"/> (<see cref="DisplayNames.FromDebugName"/>), or the name as it
    /// stands; never empty.</summary>
    public string DisplayName => DisplayNames.FromDebugName(Name) is { Length: > 0 } shown ? shown : Name;
}

public static unsafe partial class ActorAnimations
{
    // What DefineSequence staged in this process, by (mod, name): kiln.playeranim keeps the first declaration of a name
    // (an equal one again is a no-op, another is refused), and so does this record. Never removed: the declaration and the
    // served sequence last for the process, past the mod's unload.
    private static readonly object DeclaredGate = new();
    private static readonly Dictionary<(string Mod, string Name), (Guid State, TimeSpan Duration, bool Timed, AnimationClipPart? Part)> Declared = new();

    private static readonly ConcurrentDictionary<uint, byte> TimedSequences = new(); // by the sequence's id, for the life of the process

    /// <summary>Declares a one-shot animation of an actor during the mod's <see cref="Mod.OnBoot"/>. The state belongs to
    /// the actor's animation graph. Its transitions supply the blend. Duration is between 100 ms and one hour.
    /// The definition is usable after this boot generation commits and the game serves the sequence.</summary>
    /// <seealso cref="FindSequence"/>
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

    /// <summary>Like <see cref="DefineTimedSequence"/>, playing only part of the state's clip. Supply the clip
    /// the creature's timed state uses. The state has one clock, so every sequence for it must use the same part.
    /// The sequence duration still runs from the step it starts. Read the request with <see cref="FindSequence"/>.
    /// Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <exception cref="ArgumentException">The clip is missing, the two seconds are equal or negative, the speed
    /// is not positive, or a number is not finite.</exception>
    [BootThreadOnly]
    public static bool DefineSequencePart(BootContext boot, string name, Guid state, TimeSpan duration, AnimationClipPart part)
    {
        if (part.Clip == Guid.Empty || !float.IsFinite(part.From) || !float.IsFinite(part.To ?? 0) || !float.IsFinite(part.Speed) ||
            part.From < 0 || part.To < 0 || part.From == part.To || part.Speed <= 0)
            throw new ArgumentException("Give the state's clip, two different nonnegative seconds and positive speed. All numbers must be finite.", nameof(part));
        return Define(boot, name, state, duration, timed: true, part);
    }

    // A part to the end of the clip names no second, as a pose's does.
    private static readonly JsonSerializerOptions OpenEnd = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static bool Define(BootContext boot, string name, Guid state, TimeSpan duration, bool timed, AnimationClipPart? part = null)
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
        var json = part is { } section
            ? JsonSerializer.SerializeToUtf8Bytes(new { mod = boot.ModId, generation = boot.Generation, name, state, duration = ticks, timed,
                part = new { clip = section.Clip, from = section.From, to = section.To, speed = section.Speed, loop = section.Loop } }, OpenEnd)
            : timed
            ? JsonSerializer.SerializeToUtf8Bytes(new { mod = boot.ModId, generation = boot.Generation, name, state, duration = ticks, timed })
            : JsonSerializer.SerializeToUtf8Bytes(new { mod = boot.ModId, generation = boot.Generation, name, state, duration = ticks });
        bool staged;
        fixed (byte* p = json)
            staged = table->DefineJson(new NativeStr { Ptr = p, Len = (nuint)json.Length }, null, 0, null) == 0;
        if (!staged) return false;
        lock (DeclaredGate) Declared.TryAdd((boot.ModId, name), (state, duration, timed, part));
        if (timed) TimedSequences.TryAdd(PlayerAnimStates.IdOf(SequenceGuid(boot.ModId, name)), 0);
        return true;
    }

    /// <summary>Mod <paramref name="mod"/>'s actor sequence <paramref name="name"/> as <see cref="DefineSequence"/> or
    /// <see cref="DefineTimedSequence"/> declared it in this process, and whether the game serves it (<see cref="ActorSequenceInfo.Served"/>). Null: the mod
    /// declared no such sequence here: a declaration <see cref="DefineSequence"/> refused (answered false) is not kept,
    /// and a later one of a name that differs from the first is refused, so the first declaration answers. A
    /// declaration stays for the process, as the served sequence does: after the mod unloads it is still answered (and
    /// <see cref="Play"/> still refuses an unloaded mod). Any mod's sequence can be read; names compare exactly. Both
    /// sides, any thread: the declaration answers everywhere; whether the game serves it only on the authoritative server
    /// tick while a server world runs (elsewhere <see cref="ActorSequenceInfo.Served"/> is null). Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <param name="mod">The declaring mod's id.</param>
    /// <param name="name">The sequence's name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="mod"/> or <paramref name="name"/> is null.</exception>
    /// <seealso cref="DefineSequence"/>
    [AnyThread]
    public static ActorSequenceInfo? FindSequence(string mod, string name)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(name);
        (Guid State, TimeSpan Duration, bool Timed, AnimationClipPart? Part) declared;
        lock (DeclaredGate)
            if (!Declared.TryGetValue((mod, name), out declared)) return null;
        var (served, reason) = ServedNow(mod, name);
        return new ActorSequenceInfo
        {
            Mod = mod,
            Name = name,
            State = declared.State,
            Duration = declared.Duration,
            Timed = declared.Timed,
            Part = declared.Part,
            Served = served,
            Reason = reason,
        };
    }

    // Whether the game serves the sequence: kiln.playeranim's sequence_asset, as Play asks it. It answers only on the server
    // tick outside a world program; elsewhere null.
    private static (bool? Served, string? Reason) ServedNow(string mod, string name)
    {
        const string NotHere = "whether the game serves it is read on the authoritative server tick while a server world runs";
        if (!Game.IsTickThread || TaskBackend.Current is not { OnServerTick: true, ServerSession: not 0 }) return (null, NotHere);
        var table = PlayerAnimNative.Get();
        if (!PlayerAnimNative.HasRuntime(table)) return (false, "animation runtime is unavailable");
        var bytes = SequenceGuid(mod, name).ToByteArray();
        uint duration;
        int rc;
        fixed (byte* p = bytes) rc = table->SequenceAsset(p, &duration);
        return rc switch
        {
            0 => (true, null),
            2 => (false, "the animation sequence is absent from this boot generation"),
            4 => (null, NotHere),  // KILN_ERR_WRONG_THREAD: inside a world program
            _ => (false, RuntimeReason(rc)),
        };
    }

    /// <summary>Requests this mod's declared animation on the actor. A higher priority interrupts a lower one;
    /// equal priorities keep the earliest live request. Native actions keep precedence: a request waits while one runs, also one that
    /// begins in the same step before the sequence was ever shown, or while a
    /// ranged weapon is not put away, <see cref="AnimationLease.Reason"/> says so, and a looping action of the game's holds it
    /// for as long as it loops. A creature on the ground stands still while the
    /// sequence plays; for a clip on one that keeps moving use <see cref="OverrideLocomotionStates"/>.
    /// <see cref="FindSequence"/> says whether the game serves the sequence before you ask. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) plays nothing and is refused (the mod has
    /// unloaded).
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
        if (LiveCaller("ActorAnimations.Play") is not { } owner) return new(null, LateReason);
        var guid = SequenceGuid(owner.Info.Id, sequence);
        return Play(owner, actor, guid, priority, resume: false, StartOnly(guid));
    }

    /// <summary>Requests this mod's sequence as <see cref="Play"/> does, beginning at a moment of the server's clock: in a
    /// moment (<see cref="AnimationStart.In"/>), or some seconds in (<see cref="AnimationStart.Ago"/>). Give a player's pose
    /// the same start (<see cref="PlayerAnimStates.RequestPoseFrom"/>), and every screen draws the two from the same
    /// moment. The sequence has to be declared with <see cref="DefineTimedSequence"/>. Its duration counts from the
    /// step the creature takes it up, not from the start. A late call (code of a mod that already unloaded: its own thread, a timer
    /// or an await that resumed after it) plays nothing and is refused (the mod has unloaded). Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">The creature.</param>
    /// <param name="sequence">The sequence's name in this mod.</param>
    /// <param name="start">When it begins, or began; <c>default</c>: when it is played.</param>
    /// <param name="priority">As for <see cref="Play"/>.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest PlayFrom(EntityId actor, string sequence, AnimationStart start, int priority = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(sequence);
        if (LiveCaller("ActorAnimations.PlayFrom") is not { } owner) return new(null, LateReason);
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
