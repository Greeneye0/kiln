// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The result of requesting an animation layer for a server actor.</summary>
/// <param name="Lease">The mod-owned request handle, or null if the request was refused.</param>
/// <param name="Reason">The reason for refusal, or null if the request was accepted.</param>
public sealed record AnimationRequest(AnimationLease? Lease, string? Reason) : IKilnResult
{
    /// <summary>The request belongs to the calling mod and was accepted.</summary>
    public bool Ok => Lease is not null;
}

/// <summary>A world- and spawn-qualified request owned by the mod that made it.</summary>
public sealed class AnimationLease
{
    internal AnimationLease() { }

    /// <summary>The status of this request. Read on the server tick.</summary>
    [ServerOnly, TickThreadOnly]
    public AnimationPlaybackStatus Status { get; internal set; }

    /// <summary>Why the request isn't playing, in words, when Kiln knows more than <see cref="Status"/> says; null while it
    /// plays and when there is nothing to add. A number held with <see cref="ActorAnimations.HoldGraphInput"/> says here that
    /// another hold wins, that the creature's graph has no place left, or what ended it. Other requests say nothing yet. Read
    /// on the server tick. Since 0.2.0-dev.33.28.</summary>
    [ServerOnly, TickThreadOnly]
    public string? Reason { get; internal set; }
}

/// <summary>The life of an animation request.</summary>
public enum AnimationPlaybackStatus
{
    /// <summary>Waiting for the next step, another request or a native animation to finish.</summary>
    Waiting,
    /// <summary>The actor has taken the sequence or the locomotion override has been applied.</summary>
    Playing,
    /// <summary>The sequence reached its end.</summary>
    Completed,
    /// <summary>A different animation claimed the actor.</summary>
    Interrupted,
    /// <summary>The owner released the layer.</summary>
    Released,
    /// <summary>The actor or its world went away, or the write became unavailable.</summary>
    Unavailable,
}

/// <summary>Animation-only requests on the authoritative server world.</summary>
public static unsafe partial class ActorAnimations
{
    // Locomotion is separate from action sequences. Each actor has one winner for the pair.
    private const int MaximumRequests = 512;
    private const int StaleTarget = 101;
    private static readonly Dictionary<AnimationLease, Request> Requests = new();
    private static readonly Dictionary<PlayerAnimNative.Target, ActorLayers> Layers = new();
    private static readonly HashSet<ModContext> Owners = new();
    private static IDisposable? _tick;


    /// <summary>Supplies the actor's declared idle and moving states. Null leaves that field to the game.
    /// Higher priority wins. Equal priority keeps the first live request. Applies on the next server step. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) requests nothing and is refused (the mod
    /// has unloaded).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest OverrideLocomotion(EntityId actor, Guid? idle, Guid? moving, int priority = 0)
        => OverrideLocomotionCore(actor, HashStates(idle, moving), priority);

    /// <summary>Supplies idle and moving state IDs from a body's animation registry. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) requests nothing and is refused (the mod
    /// has unloaded).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest OverrideLocomotionStates(EntityId actor, uint? idle, uint? moving, int priority = 0) =>
        OverrideLocomotionCore(actor, new(idle, moving), priority);

    internal static AnimationRequest OverrideLocomotionStates(EntityId actor, uint state, int priority, Func<bool> isCurrent) =>
        OverrideLocomotionCore(actor, new(state, state), priority, isCurrent);

    private static AnimationRequest OverrideLocomotionCore(EntityId actor, LocomotionStates states, int priority,
        Func<bool>? isCurrent = null)
    {
        if (LiveCaller("ActorAnimations.OverrideLocomotion") is not { } owner) return new(null, LateReason);
        if (states == default) return new(null, "select at least one locomotion state");
        var table = PlayerAnimNative.Get();
        if (!PlayerAnimNative.HasRuntime(table)) return new(null, "animation runtime is unavailable");
        PlayerAnimNative.Target target;
        var rc = table->Capture(actor.Value, &target);
        if (rc != 0) return new(null, CaptureReason(actor, rc));
        uint a, b;
        rc = table->Locomotion(&target, &a, &b, null, null);
        if (rc != 0) return new(null, RuntimeReason(rc));
        return Add(new Request(owner, target, priority) { States = states, IsCurrent = isCurrent });
    }

    /// <summary>Updates an owned locomotion request in place. Null gives a field back to the game. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) changes nothing and returns false.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static bool SetLocomotion(AnimationLease lease, Guid? idle, Guid? moving)
        => SetLocomotionCore(lease, HashStates(idle, moving));

    /// <summary>Updates an owned locomotion request using state IDs from a body's animation registry. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) changes nothing and returns false.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static bool SetLocomotionStates(AnimationLease lease, uint? idle, uint? moving) =>
        SetLocomotionCore(lease, new(idle, moving));

    private static bool SetLocomotionCore(AnimationLease lease, LocomotionStates states)
    {
        if (!TryOwn("ActorAnimations.SetLocomotion", lease, out var request) || request.Sequence != 0) return false;
        request.States = states;
        return true;
    }

    /// <summary>Releases an owned request. Cleanup runs before the next server simulation step. Safe to call from the
    /// mod's <see cref="Mod.OnUnload"/> or after the server world ended: Kiln has already released those requests, so
    /// this returns false. A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed
    /// after it) releases nothing and returns false too.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static bool Release(AnimationLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        // the retired instance's own call (Kiln running its code as it unloads) gets 0.2.0-dev.33.23's checks (the tick
        // assertion on a worker) and then releases nothing, logged once: false, 33.23's answer too (its requests ended when
        // its unload began, so the lookup missed; DECISIONS R6 rule (b))
        if (!ModContext.TryCallerOrRetired("ActorAnimations.Release", out var mod)) return false;
        Game.AssertTickThread();
        // Release is cleanup, so it does not require a live server world or a mod that is still loading. An unloading
        // mod's requests ended when its unload began, and Step ended a gone world's requests, so the lookup misses.
        if (mod is not { } owner)
            throw new InvalidOperationException("ActorAnimations requests belong to a loaded mod");
        if (ModContext.LateCall("ActorAnimations.Release", owner)) return false;  // the retired instance, after the checks
        if (!Requests.TryGetValue(lease, out var request)) return ReleaseGraphInput(lease, owner);
        if (request.Owner != owner) return false;
        End(request, AnimationPlaybackStatus.Released);
        return true;
    }

    /// <summary>Shows a creature's look from its first picture again: the state its animation graph is in now, whoever
    /// chose it (the game, <see cref="OverrideLocomotion"/>, a clip from <see cref="Play"/>), begins again on the next
    /// server step, on every player's screen, over the state's <c>blendIn</c>. Use it for the same look twice in a row,
    /// such as two strong wing beats, without a second state of the same clips. Asked twice in one step it happens once. A
    /// state cooked with <c>"restart": false</c> stays as it is. A late call (code of a mod that already unloaded: its own
    /// thread, a timer or an await that resumed after it) restarts nothing and returns false. Since 0.2.0-dev.33.28.</summary>
    /// <param name="actor">A creature or a player that moves by itself.</param>
    /// <returns>False when there is nothing to restart it with: no such actor, no animation graph or no movement of its own,
    /// or this game build has no way to.</returns>
    /// <exception cref="InvalidOperationException">Off the server tick, or from code no loaded mod owns.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static bool Restart(EntityId actor)
    {
        if (LiveCaller("ActorAnimations.Restart") is not { } owner) return false;
        var table = GraphNumbersNative.Get();
        return table != null && table->AnimStateSet != null &&
            table->AnimStateSet(owner.Owner, actor.Value, 0u, GraphNumbersNative.RestartShown) == 0;
    }

    private static LocomotionStates HashStates(Guid? idle, Guid? moving)
    {
        static uint? Hash(Guid? value) => value is { } guid && guid != Guid.Empty ? PlayerAnimStates.IdOf(guid) : null;
        return new(Hash(idle), Hash(moving));
    }

    // The refusal of a late call: code of a mod that already unloaded (its own thread, a timer or an await that resumed
    // after it) requests nothing.
    private const string LateReason = "the mod has unloaded";

    // null: a late call, logged once, before the tick checks. The retired instance's own call (Kiln running its code as it
    // unloads, the instance on the thread) gets its 0.2.0-dev.33.23 answer: the tick assertion on a worker, the server-tick
    // check, then "ActorAnimations requests belong to a loaded mod" (R6, For R6 A4-A8)
    private static ModContext? LiveCaller(string api)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return null;
        Game.AssertTickThread();
        if (TaskBackend.Current is not { OnServerTick: true, ServerSession: not 0 })
            throw new InvalidOperationException("ActorAnimations requires the authoritative server tick");
        return mod is { Unloading: false } owner
            ? owner : throw new InvalidOperationException("ActorAnimations requests belong to a loaded mod");
    }

    private static bool TryOwn(string api, AnimationLease lease, out Request request)
    {
        if (LiveCaller(api) is not { } owner)
        {
            request = null!;
            return false;
        }
        ArgumentNullException.ThrowIfNull(lease);
        return Requests.TryGetValue(lease, out request!) && request.Owner == owner;
    }

    private static AnimationRequest Add(Request request)
    {
        if (Requests.Count >= MaximumRequests) return new(null, "animation request limit reached");
        if (!Layers.TryGetValue(request.LayerKey, out var layers))
            Layers.Add(request.LayerKey, layers = new(request.Target));
        else
            layers.Target = request.Target;
        Requests.Add(request.Lease, request);
        layers.Requests.Add(request);
        Watch(request.Owner);
        return new(request.Lease, null);
    }

    // The step that keeps requests up to date, and the end of a mod's requests when it unloads.
    private static void Watch(ModContext owner)
    {
        _tick ??= ServiceTick.Add("kiln.playeranim runtime", Step);
        if (!Owners.Add(owner)) return;
        owner.UnloadStarting += () =>
        {
            foreach (var item in Requests.Values.Where(r => r.Owner == owner).ToArray())
                End(item, AnimationPlaybackStatus.Released);
            EndGraphInputs(owner);
            Owners.Remove(owner);
            return null;
        };
    }

    private static void End(Request request, AnimationPlaybackStatus status)
    {
        request.Lease.Status = status;
        Requests.Remove(request.Lease);
        if (Layers.TryGetValue(request.LayerKey, out var layers)) layers.Requests.Remove(request);
    }

    private static void Step(in TickInfo tick)
    {
        StepGraphInputs();
        if (Layers.Count == 0) return;
        var table = PlayerAnimNative.Get();
        foreach (var (target, layers) in Layers)
        {
            if (!PlayerAnimNative.HasRuntime(table) || TaskBackend.Current?.ServerSession != target.Session)
            {
                foreach (var request in layers.Requests.ToArray()) End(request, AnimationPlaybackStatus.Unavailable);
                Layers.Remove(target);
                continue;
            }
            TickLocomotion(table, layers);
            TickSequence(table, layers, tick.Clock);
            SendPoseInputs(table, layers);
            if (layers.Requests.Count == 0 && !layers.HasLocomotion && layers.Sequence is null) Layers.Remove(target);
        }
    }

    private static void TickLocomotion(PlayerAnimNative.Table* table, ActorLayers layers)
    {
        // A controller can lose its transition before its mod's Pre handler runs. Drop that layer
        // before selecting the winner so this service tick restores the next live layer or the game's own values.
        for (var i = layers.Requests.Count - 1; i >= 0; i--)
        {
            var request = layers.Requests[i];
            if (request.IsCurrent is { } isCurrent && !isCurrent()) End(request, AnimationPlaybackStatus.Released);
        }
        var winner = Winner(layers, sequence: false);
        if (winner is null && !layers.HasLocomotion) return;
        var target = layers.Target;
        uint idle, moving;
        var rc = table->Locomotion(&target, &idle, &moving, null, null);
        if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
            rc = table->Locomotion(&target, &idle, &moving, null, null);
        if (rc == 0)
        {
            // The write recaptures the actor and may fail even after a successful read.
            // Commit the restore values only when the native pair actually changed or already matched.
            var layer = layers.Locomotion;
            var desired = layer.Apply(new(idle, moving), winner?.States ?? default);
            var newIdle = desired.Idle ?? idle;
            var newMoving = desired.Moving ?? moving;
            if (newIdle != idle || newMoving != moving)
            {
                rc = table->Locomotion(&target, &idle, &moving, &newIdle, &newMoving);
                // The layout moved after the read. Keep the original pair until the next read
                // checks the spawn again and recomputes the write against the live values.
                if (rc == StaleTarget) return;
            }
            if (rc == 0) layers.Locomotion = layer;
        }
        if (Retry(rc)) return;
        layers.HasLocomotion = rc == 0 && winner is not null;
        for (var i = layers.Requests.Count - 1; i >= 0; i--)
        {
            var request = layers.Requests[i];
            if (request.Sequence != 0) continue;
            if (rc != 0) End(request, AnimationPlaybackStatus.Unavailable);
            else request.Lease.Status = request == winner ? AnimationPlaybackStatus.Playing : AnimationPlaybackStatus.Waiting;
        }
    }

    private static Request? Winner(ActorLayers layers, bool sequence)
    {
        Request? best = null;
        foreach (var request in layers.Requests)
        {
            if ((request.Sequence != 0) != sequence) continue;
            if (best is null || request.Priority > best.Priority) best = request;
        }
        return best;
    }

    private static bool Retry(int rc) => rc is 102 or 103; // world.ecs_read Unreadable or Busy

    private static string CaptureReason(EntityId actor, int rc)
    {
        if (rc == 3 && !actor.IsPlayer && Capabilities.Get("anim.nonplayer_identity") is
            { Reason: CapabilityReason.Policy, ReasonText: { Length: > 0 } reason })
            return $"non-player playback is held: {reason}";
        return RuntimeReason(rc);
    }

    private static string RuntimeReason(int rc) => rc switch
    {
        2 => "the actor or its animation component is absent",
        3 => "the build has no qualified mapping for this animation operation",
        4 => "animation requires the server tick outside a world program",
        StaleTarget => "the actor or world was replaced",
        102 or 103 => "the actor could not be read this step",
        _ => $"animation operation refused ({rc})",
    };

    // Ground/attachment transitions can add or remove components on the same entity without replacing it.
    // Refresh only the ECS layout while keeping entity, generation, world session and player session pinned.
    // Propagate transient Capture failures (such as Busy/Unreadable) into rc so callers retry next tick;
    // a SameSpawn mismatch keeps rc at StaleTarget.
    private static bool TryRefreshTarget(PlayerAnimNative.Table* table, ActorLayers layers,
        ref PlayerAnimNative.Target target, ref int rc)
    {
        PlayerAnimNative.Target current;
        var captureRc = table->Capture(target.Entity, &current);
        if (captureRc != 0)
        {
            rc = captureRc;
            return false;
        }
        if (SameSpawn(current) != SameSpawn(target)) return false;
        layers.Target = target = current;
        return true;
    }

    // Native capture always supplies a layout. Zero identifies the managed layer entry for one live spawn.
    private static PlayerAnimNative.Target SameSpawn(PlayerAnimNative.Target target) => target with { Layout = 0 };

    private sealed class ActorLayers(PlayerAnimNative.Target target)
    {
        public PlayerAnimNative.Target Target = target;
        public readonly List<Request> Requests = new();
        public LocomotionLayer Locomotion;
        public bool HasLocomotion;
        public ActiveSequence? Sequence;
    }

    private sealed class Request(ModContext owner, PlayerAnimNative.Target target, int priority)
    {
        public readonly ModContext Owner = owner;
        public readonly PlayerAnimNative.Target Target = target;
        public readonly int Priority = priority;
        public readonly AnimationLease Lease = new();
        public LocomotionStates States;
        public Func<bool>? IsCurrent;
        public uint Sequence;
        public PlayerAnimNative.Target LayerKey => SameSpawn(Target);
        public uint Duration;
        public bool Resume;
        public PoseInputs? Inputs;
    }
}
