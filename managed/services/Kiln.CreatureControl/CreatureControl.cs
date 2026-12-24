// SPDX-License-Identifier: MIT
// Kiln.CreatureControl: the managed face of kiln.creature_control (19d §5.2). A mod that drives a creature body by its
// input (an NPC brain, a pet's follower) asks the broker for a lease, waits until it is Active, writes only while the
// lease can drive, and releases it; the broker owns the body's AI-off layer and its SteeringAgent, and restores the body
// when the last lease ends. The calling mod is the lease's owner. The body is bound implicitly (as a game creature with
// its AI). Permanent ground movers have their own spawn and retirement lifecycle.
// Rows: kiln.creature_control (the table: queries, waits and releases) and creature_control (new acquisitions).
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// Leases on creature bodies, from the one broker that owns a controlled body's movement (service
/// <c>kiln.creature_control</c>). Acquire is admission only; <see cref="WaitActive"/> tells when the body is yours
/// (its own AI is off and its SteeringAgent removed, so the input you write moves it); <see cref="Release"/> gives it back
/// and the broker restores what it changed. Every lease change is a <see cref="ControlChangedEvent"/>. A lease belongs to
/// the mod that acquired it and is released when that mod unloads. Since 0.2.0-dev.28.
/// </summary>
[ServerOnly]
public static unsafe partial class CreatureControl
{
    /// <summary>The capability names.</summary>
    internal static class Caps
    {
        /// <summary>The native table is here (the core's row): queries, waits and releases work.</summary>
        public const string Service = "kiln.creature_control";

        /// <summary>The broker can take new leases (reported by kiln.creature_control: the layout guard matched, its world
        /// program and the AI switch are there).</summary>
        public const string Operational = "creature_control";
        /// <summary>Ground steering works: <see cref="DriveGround"/> and <see cref="SpawnGroundMover"/>.</summary>
        public const string Ground = "creature_control.ground";
        /// <summary>Scripted flight works: takeoff, hover and momentum steering, inspection and release.</summary>
        public const string Flight = "creature_control.flight";
        /// <summary>Controlled landing on a chosen surface works (<see cref="LandFlight"/>).</summary>
        public const string Landing = "creature_control.flight.landing";
        /// <summary>A player can fly on a creature: take-off and velocity flight for a ridden body.</summary>
        public const string Ridden = "creature_control.flight.ridden";
        /// <summary>A flight can give the creature a collision body of its own (<see cref="FlightTakeOff.Body"/>).</summary>
        public const string FlightBody = "creature_control.flight.body";
        /// <summary>Flight can start without an explicit profile, from the body's spawned speed and declared limits.</summary>
        public const string FlightProfiles = "creature_control.flight.profiles";

        internal static readonly ServiceCapRows Rows = new(Service, Report);

        private static void Report()
        {
            // Native publishes the operational rows when its table and optional entry points are present.
            var table = CreatureControlNative.T;
            if (table == null && Capabilities.Get(Operational).Reason == CapabilityReason.Unknown)
                ServiceCaps.Static(Operational, false, CapabilityReason.ServiceMissing, "kiln.creature_control is not loaded", Service);
            if (table == null || table->Header.Size < sizeof(CreatureControlNative.GroundTable) ||
                ((CreatureControlNative.GroundTable*)table)->DriveGround == null)
                ReportMissing(Ground, "kiln.creature_control with ground drive is not loaded");
            ReportMissing(Flight, "kiln.creature_control with scripted flight is not available");
            ReportMissing(Landing, "kiln.creature_control with controlled landing is not available");
            ReportMissing(Ridden, "kiln.creature_control with flight for a rider is not available");
            ReportMissing(FlightBody, "kiln.creature_control with a flight's own collision body is not available");
            ReportMissing(FlightProfiles, "kiln.creature_control with default flight profiles is not available");
        }

        private static void ReportMissing(string capability, string why)
        {
            if (Capabilities.Get(capability).Reason == CapabilityReason.Unknown)
                ServiceCaps.Static(capability, false, CapabilityReason.ServiceMissing, why, Service);
        }
    }

    static CreatureControl() => Caps.Rows.Ensure();

    private const double MinWait = 0.01, MaxWait = 10;

    /// <summary>True when kiln.creature_control is loaded (row <c>kiln.creature_control</c>). New leases also need
    /// <c>creature_control</c> (<see cref="Capabilities.Is"/>).</summary>
    [AnyThread]
    public static bool Available => CreatureControlNative.T != null;

    /// <summary>A new request id for the calling mod (unique, increasing). Take it right before <see cref="Acquire"/>:
    /// an id at or below one already admitted is refused as expired. A late call (code of the mod after it unloaded: from
    /// a thread, a timer or an await) takes no id and answers id 0, none (since 1.0).</summary>
    /// <exception cref="KilnUnavailableException"><c>kiln.creature_control</c> is not loaded.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the ids are used up.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static ControlRequestId NewRequestId()
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) takes nothing, before the tick check.
        // The unloading instance's own call (a Retiring handler) takes its id as before: an id changes nothing in the
        // world, and Acquire refuses that instance after its own checks
        if (!ModContext.TryCallerOrRetired("CreatureControl.NewRequestId", out var mod)) return default;
        var t = Table("CreatureControl.NewRequestId");
        ulong id = 0;
        var rc = t->NextRequest(OwnerOf(mod), &id);
        if (rc == CreatureControlNative.BufferTooSmall) throw new InvalidOperationException("request ids are used up for this mod");
        Check(rc, "CreatureControl.NewRequestId");
        return new ControlRequestId(id);
    }

    /// <summary>Asks for a lease on <paramref name="body"/> in <paramref name="role"/>. Admission only: an admitted lease
    /// is Pending and grants nothing until <see cref="WaitActive"/> says it is Active. The body is bound as a game creature
    /// with its own AI; the binding goes when the mod's last lease on it ends.</summary>
    /// <returns>Ok with the Pending lease; or Ok false with the broker's reason (the body is gone or taken, a ceiling, an
    /// expired request id, the body cannot be controlled). A late call (code of the mod after it unloaded: from a thread, a
    /// timer or an await) asks for nothing, whatever its arguments: Ok false, "the mod owner was retired" (since 1.0).</returns>
    /// <exception cref="ArgumentException">No body, a player or reserved id, role None, Quarantine or Vehicle (vehicles
    /// use <see cref="SpawnGroundMover"/>), request id 0, or a request id used for another request.</exception>
    /// <exception cref="KilnUnavailableException"><c>creature_control</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Operational)]
    public static ControlRequestResult Acquire(EntityRef body, ControlRole role, ControlRequestId requestId)
    {
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) asks for nothing, first: the id 0
        // a late NewRequestId answers is no reason to throw from its thread
        if (!ModContext.TryCallerOrRetired("CreatureControl.Acquire", out var mod)) return Refused(LateReason);
        if (body.IsNone) throw new ArgumentException("no body", nameof(body));
        if (body.Id.Value < 1024 || body.Id.Value > 0x7fffffff)
            throw new ArgumentException($"entity {body.Id} is a player or a reserved id, not a body Kiln can control", nameof(body));
        if (role is ControlRole.None or ControlRole.Quarantine or ControlRole.Vehicle || !Enum.IsDefined(role))
            throw new ArgumentException(role == ControlRole.Vehicle
                ? "create an owned Vehicle lease with CreatureControl.SpawnGroundMover"
                : $"role {role} cannot be requested", nameof(role));
        if (requestId.Value == 0) throw new ArgumentException("request id 0", nameof(requestId));
        var t = Table("CreatureControl.Acquire");
        if (!Capabilities.Is(Caps.Operational)) throw Off(Caps.Operational, "the creature control broker cannot take new leases");
        if (ModContext.LateCall("CreatureControl.Acquire", mod)) return Refused(LateReason);  // the unloading instance's own call: checked, asks nothing
        // the mod's unload releases its leases: subscribed before anything is asked (refused when it went meanwhile)
        if (mod is not null) lock (Gate) if (!WatchRetirement(mod)) return Refused(LateReason);
        return AcquireCore(t, OwnerOf(mod), mod, body, role, requestId);
    }

    // Kiln's own services (Kiln.Blocks' brains): a lease under the service's own native owner, for a body the mod `mod`
    // defined (released when that mod unloads). Tick thread; the caller checked the row creature_control. waitForReady (a
    // base role; Kiln.Pets): while nobody is near the body the lease waits Pending however long, instead of failing after 5 s.
    internal static ControlRequestResult AcquireAs(string service, ModContext? mod, EntityRef body, ControlRole role, bool waitForReady = false)
    {
        var t = Table("CreatureControl.Acquire");
        var owner = ServiceOwner(service);
        ulong id = 0;
        if (t->NextRequest(owner, &id) != CreatureControlNative.Ok) return Refused("the request ids of this service are used up");
        var r = AcquireCore(t, owner, mod, body, role, new ControlRequestId(id), waitForReady ? CreatureControlNative.WaitForReady : 0);
        if (!r.Ok && r.Reason?.StartsWith("Capacity", StringComparison.Ordinal) == true) LogHolders(service, owner);
        return r;
    }

    private static readonly Dictionary<string, double> HoldersTold = new(StringComparer.Ordinal);

    // The broker's own line names the holders it knows, and a service of Kiln's is one of them: this one says for which mods it
    // holds its leases, as often (once a minute of simulation time).
    private static void LogHolders(string service, ulong owner)
    {
        string who;
        lock (Gate)
        {
            var now = SimSeconds;
            if (HoldersTold.TryGetValue(service, out var told) && now >= told && now - told < 60) return;
            HoldersTold[service] = now;
            who = string.Join(", ", Tracked.Values.Where(l => l.Owner == owner && !l.Last.IsTerminal).GroupBy(l => l.Mod?.Info.Id ?? "no mod", StringComparer.Ordinal)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}"));
        }
        if (who.Length > 0) Backend.Current.Log(0, LogLevel.Warn, $"kiln.creature_control: {service} holds its open leases for: {who}");
    }

    // can_drive, the broker's authority, for a lease this face tracks (any thread): the lease's own owner, key and the
    // transition sequence it is Active with. False for every lease it does not track.
    internal static bool CanDriveNow(ControlLeaseId lease)
    {
        var t = CreatureControlNative.T;
        if (t == null || lease.Value == 0) return false;
        Lease? known;
        lock (Gate) Tracked.TryGetValue(lease.Value, out known);
        if (known is null || Query(t, lease.Value) is not { CanDrive: true } now) return false;
        uint drive = 0;
        return t->CanDrive(known.Owner, lease.Value, known.Key, now.TransitionSequence, &drive) == CreatureControlNative.Ok && drive == 1;
    }

    // Presentation following a ground controller uses the same caller and transition as ground input.
    internal static bool CanDriveGround(ulong owner, ControlLeaseSnapshot authority)
    {
        var t = CreatureControlNative.T;
        if (t == null || owner == 0 || !authority.CanDrive ||
            authority.EffectiveRole is ControlRole.None or ControlRole.PetCombat or ControlRole.EngineGuard)
            return false;
        var key = new CreatureControlNative.BodyKey
        {
            WorldEpoch = authority.Body.WorldEpoch,
            BodyGeneration = authority.Body.BodyGeneration,
            Entity = authority.Body.Entity.Value,
        };
        uint drive = 0;
        return t->CanDrive(owner, authority.Lease.Value, key, authority.TransitionSequence, &drive) == CreatureControlNative.Ok && drive == 1;
    }

    // Releases a lease this face tracks under its own owner, without a task to wait on (tick thread).
    internal static void ReleaseNow(ControlLeaseId lease)
    {
        var t = CreatureControlNative.T;
        if (t == null || lease.Value == 0 || !Game.IsTickThread) return;
        ulong owner;
        lock (Gate) owner = Tracked.TryGetValue(lease.Value, out var known) ? known.Owner : 0;
        if (owner != 0) t->ReleaseControl(owner, lease.Value);
    }

    // Kiln's own services: a lease this face tracks ended (its first terminal state), at the service tick (tick thread).
    internal static event Action<ControlLeaseSnapshot>? LeaseEnded;

    // Kiln's own services (Kiln.Pets): latches the body's quarantine (cause 1-9, KILN_CONTROL_CAUSE_*): every lease of it
    // loses authority at once and its root is denied; the broker retires its rows once the body is gone. Any thread, no
    // game call. False when the broker has no such body (or no table).
    internal static bool QuarantineBody(ControlBodyKey body, uint cause)
    {
        var t = CreatureControlNative.T;
        if (t == null) return false;
        var key = new CreatureControlNative.BodyKey { WorldEpoch = body.WorldEpoch, BodyGeneration = body.BodyGeneration, Entity = body.Entity.Value };
        return t->Quarantine(key, cause) == CreatureControlNative.Ok;
    }

    // Kiln's own services: root_policy of the broker (1: the root is quarantined or retired). Any thread.
    internal static bool RootDenied(ulong worldEpoch, EntityId root)
    {
        var t = CreatureControlNative.T;
        return t != null && t->RootPolicy(worldEpoch, root.Value) != 0;
    }

    private static readonly Dictionary<string, ulong> ServiceOwners = new(StringComparer.Ordinal);

    private static ulong ServiceOwner(string service)
    {
        lock (Gate)
        {
            if (ServiceOwners.TryGetValue(service, out var have)) return have;
            var made = Backend.Current.OwnerCreate(service);
            if (made == 0) made = ModContext.TryCaller(service, out var mod) ? OwnerOf(mod) : FacadeOwner();
            ServiceOwners[service] = made;
            return made;
        }
    }

    private static ControlRequestResult AcquireCore(CreatureControlNative.Table* t, ulong owner, ModContext? mod, EntityRef body,
        ControlRole role, ControlRequestId requestId, uint flags = 0)
    {
        // The native request payload includes its original body generation. Auto-unbinding after a terminal lease must
        // not turn a retry of that same request into a new bind/generation and hence RequestConflict.
        RetainedRequest? replay;
        lock (Gate)
        {
            if (_requestGeneration != ServiceTick.Generation)
            {
                Requests.Clear();
                _requestGeneration = ServiceTick.Generation;
            }
            Requests.TryGetValue((owner, requestId.Value), out replay);
        }
        if (replay is not null && Query(t, replay.Lease) is null)
        {
            lock (Gate) Requests.Remove((owner, requestId.Value));
            replay = null;
        }
        if (replay is not null)
        {
            if (replay.Body.Entity != body.Id.Value || replay.Role != role)
                throw new ArgumentException("RequestConflict: this request id was used for another request", nameof(requestId));
            var repeat = new CreatureControlNative.Request
            {
                Size = (uint)sizeof(CreatureControlNative.Request), Role = (uint)role, Body = replay.Body, RequestId = requestId.Value,
            };
            CreatureControlNative.State repeated = default;
            repeated.Size = (uint)sizeof(CreatureControlNative.State);
            Check(t->AcquireControl(owner, &repeat, &repeated), "CreatureControl.Acquire");
            var state = Convert(in repeated);
            return new ControlRequestResult(repeated.Lease != 0, repeated.Lease == 0 ? state.Reason : null, state.Lease, state);
        }
        if (body.HasSerial && !StillThere(body)) return Refused($"BodyGone: entity {body} is not the body it was");
        CreatureControlNative.BodyKey key;
        var rc = t->BindBody(owner, body.Id.Value, CreatureControlNative.BaselineEnemy, 1, &key);
        switch (rc)
        {
            case CreatureControlNative.Ok: break;
            case CreatureControlNative.NotFound: return Refused($"BodyGone: entity {body} does not exist");
            case CreatureControlNative.InvalidArgument:
                return Refused($"the body {body} is not a game creature Kiln can lease (a player, or bound as a body without AI)");
            case CreatureControlNative.Unavailable:
                return Capabilities.Is(Caps.Operational)
                    ? Refused($"the body {body} cannot be controlled: no Actor or ActorInput, or its SteeringAgent is already gone " +
                              "(ExternalController: another mod or loader moves it); kiln.log says which")
                    : throw Off(Caps.Operational, "the creature control broker cannot take new leases");
            case CreatureControlNative.BufferTooSmall: return Refused("Capacity: 256 bodies are bound");
            default: Check(rc, "CreatureControl.Acquire"); break;
        }
        var request = new CreatureControlNative.Request
        {
            Size = (uint)sizeof(CreatureControlNative.Request), Role = (uint)role, Body = key, RequestId = requestId.Value, Flags = flags,
        };
        CreatureControlNative.State s = default;
        s.Size = (uint)sizeof(CreatureControlNative.State);
        rc = t->AcquireControl(owner, &request, &s);
        var snapshot = rc is CreatureControlNative.Ok or CreatureControlNative.InvalidArgument ? Convert(in s) : null;
        if (rc == CreatureControlNative.InvalidArgument)
        {
            DropBindingIfUnused(owner, key);
            throw new ArgumentException(snapshot?.Reason ?? "the request was refused as invalid", nameof(requestId));
        }
        Check(rc, "CreatureControl.Acquire");
        if (s.Lease == 0)
        {
            DropBindingIfUnused(owner, key);
            return new ControlRequestResult(false, snapshot!.Reason, default, snapshot);
        }
        Track(s.Lease, owner, key, mod, mine: true, snapshot!);
        lock (Gate) Requests[(owner, requestId.Value)] = new RetainedRequest(key, role, s.Lease);
        return new ControlRequestResult(true, null, new ControlLeaseId(s.Lease), snapshot);
    }

    /// <summary>Waits until <paramref name="lease"/> is Active (the body is yours), at most
    /// <paramref name="timeoutSimSeconds"/> of simulation time. A timeout answers Ok false and keeps the lease: release it
    /// yourself if you give up. A lease that ended answers Ok false with its reason. A late call (code of the mod after it
    /// unloaded: from a thread, a timer or an await) waits for nothing: Ok false, "the mod owner was retired", no snapshot
    /// (since 1.0).</summary>
    /// <exception cref="ArgumentException">Lease 0, or a timeout that is non-finite or not above zero.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.creature_control</c> is not loaded.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static Task<ControlLeaseResult> WaitActive(ControlLeaseId lease, double timeoutSimSeconds = 0.5)
    {
        if (lease.Value == 0) throw new ArgumentException("lease 0", nameof(lease));
        if (!double.IsFinite(timeoutSimSeconds) || timeoutSimSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutSimSeconds), timeoutSimSeconds, "a wait must be a finite duration above zero");
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) waits for nothing, before the tick check
        if (!ModContext.TryCallerOrRetired("CreatureControl.WaitActive", out var mod)) return Task.FromResult(LateLease);
        var t = Table("CreatureControl.WaitActive");
        if (ModContext.LateCall("CreatureControl.WaitActive", mod)) return Task.FromResult(LateLease);  // the unloading instance's own call
        if (timeoutSimSeconds < MinWait || timeoutSimSeconds > MaxWait)
            SoftLimits.WarnOnce("CreatureControl.WaitActive.Timeout",
                () => $"CreatureControl.WaitActive: timeout {timeoutSimSeconds:G} s is outside the tested 0.01..10 s range; very short waits may time out before the next step, and long waits stay pending until the lease activates, ends, or the mod unloads",
                mod);
        var now = Query(t, lease.Value);
        if (now is null) return Task.FromResult(new ControlLeaseResult(false, NoLeaseReason, null));
        if (now.CanDrive) return Task.FromResult(new ControlLeaseResult(true, null, now));
        if (now.IsTerminal) return Task.FromResult(new ControlLeaseResult(false, now.Reason, now));
        var wait = new Waiter(WaitKind.Active, mod, SimSeconds + timeoutSimSeconds);
        lock (Gate)
        {
            if (!WatchRetirement(wait.Mod)) return Task.FromResult(LateLease);  // it went meanwhile: nothing waits for it
            var tracked = TrackLocked(lease.Value, 0, now.Body, null, mine: false, now);
            tracked.Waiters.Add(wait);
        }
        EnsureTick();
        return wait.Source.Task;
    }

    /// <summary>The lease as the broker has it now; null when it has no such lease: unknown, or ended and no longer kept (10
    /// minutes of simulation time, less when a new lease needs its place). Any lease, also one a native service holds.</summary>
    /// <exception cref="ArgumentException">Lease 0.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.creature_control</c> is not loaded.</exception>
    [AnyThread]
    [RequiresCapability(Caps.Service)]
    public static ControlLeaseSnapshot? Inspect(ControlLeaseId lease)
    {
        if (lease.Value == 0) throw new ArgumentException("lease 0", nameof(lease));
        var t = CreatureControlNative.T;
        if (t == null) throw Off(Caps.Service, "kiln.creature_control is not loaded");
        return Query(t, lease.Value);
    }

    /// <summary>Releases the calling mod's lease. Drive permission ends at once; the task completes when the broker has
    /// restored the body (or handed it to the next lease) and the lease is Released: Ok. Releasing a lease that already
    /// ended Released is Ok again (its reason kept); one that ended by a failure (the body or the world gone, a restore
    /// that failed) answers Ok false with that reason. A late call (code of the mod after it unloaded: from a thread, a timer
    /// or an await) releases nothing (the unload released the mod's leases): Ok false, "the mod owner was retired", no
    /// snapshot (since 1.0).</summary>
    /// <exception cref="ArgumentException">Lease 0.</exception>
    /// <exception cref="KilnUnavailableException"><c>kiln.creature_control</c> is not loaded.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static Task<ControlLeaseResult> Release(ControlLeaseId lease)
    {
        if (lease.Value == 0) throw new ArgumentException("lease 0", nameof(lease));
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) releases nothing, before the tick check
        if (!ModContext.TryCallerOrRetired("CreatureControl.Release", out var mod)) return Task.FromResult(LateLease);
        var t = Table("CreatureControl.Release");
        // the unloading instance's own call: checked as before, then releases nothing (its unload releases its leases)
        if (ModContext.LateCall("CreatureControl.Release", mod)) return Task.FromResult(LateLease);
        var owner = OwnerOf(mod);
        var rc = t->ReleaseControl(owner, lease.Value);
        var now = Query(t, lease.Value);
        if (rc == CreatureControlNative.NotFound)
            return Task.FromResult(now is null
                ? new ControlLeaseResult(false, NoLeaseReason, null)
                : new ControlLeaseResult(false, "the lease belongs to another owner", now));
        Check(rc, "CreatureControl.Release");
        if (now is null) return Task.FromResult(new ControlLeaseResult(false, NoLeaseReason, null));
        if (now.IsTerminal) return Task.FromResult(Ended(now));
        var wait = new Waiter(WaitKind.Released, mod, double.PositiveInfinity);
        lock (Gate)
        {
            if (!WatchRetirement(wait.Mod)) return Task.FromResult(LateLease);  // it went meanwhile: nothing waits for it
            var tracked = TrackLocked(lease.Value, owner, now.Body, null, mine: false, now);
            tracked.Waiters.Add(wait);
        }
        EnsureTick();
        return wait.Source.Task;
    }

    // ---- the tracked leases ----

    private enum WaitKind { Active, Released }

    private sealed class Waiter(WaitKind kind, ModContext? mod, double deadline)
    {
        public readonly WaitKind Kind = kind;
        public readonly ModContext? Mod = mod;
        public readonly double Deadline = deadline;
        public readonly TaskCompletionSource<ControlLeaseResult> Source = new();
    }

    private sealed class Lease(ulong handle, ulong owner, CreatureControlNative.BodyKey key, ModContext? mod, bool mine, ControlLeaseSnapshot last)
    {
        public readonly ulong Handle = handle;
        public ulong Owner = owner;
        public readonly CreatureControlNative.BodyKey Key = key;
        public ModContext? Mod = mod;
        public bool Mine = mine;  // acquired here: its binding reference is dropped when it ends
        public ControlLeaseSnapshot Last = last;
        public FlightPhase? Flight;  // the last phase read for FlightPhaseChangedEvent; null: none read yet, or nobody listened
        public readonly List<Waiter> Waiters = [];
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<ulong, Lease> Tracked = [];
    private sealed record RetainedRequest(CreatureControlNative.BodyKey Body, ControlRole Role, ulong Lease);
    private static readonly Dictionary<(ulong Owner, ulong Request), RetainedRequest> Requests = [];
    private static int _requestGeneration = -1, _requestPolls;
    private static readonly Dictionary<(ulong Owner, ulong Epoch, ulong Generation, uint Entity), int> Bindings = [];
    private static readonly HashSet<ModContext> Watched = [];
    private static IDisposable? _tick;
    private static int _tickGeneration = -1;
    private static double _simSeconds;
    private static ulong _facadeOwner;

    // simulation seconds counted by the service tick (the 60 Hz game clock)
    private static double SimSeconds => Volatile.Read(ref _simSeconds);

    private static void Track(ulong handle, ulong owner, CreatureControlNative.BodyKey key, ModContext? mod, bool mine, ControlLeaseSnapshot first)
    {
        lock (Gate) TrackLocked(handle, owner, first.Body, key, mine, first, mod);
        EnsureTick();
    }

    private static Lease TrackLocked(ulong handle, ulong owner, ControlBodyKey body, CreatureControlNative.BodyKey? native, bool mine,
        ControlLeaseSnapshot last, ModContext? mod = null)
    {
        // A mod's own calls subscribed it before asking (Acquire, SpawnGroundMover). Kiln's own lease for a mod's body
        // (AcquireAs) subscribes here; refused for a mod already gone, whose lease then ends with the lease itself.
        _ = WatchRetirement(mod);
        if (Tracked.TryGetValue(handle, out var have))
        {
            if (mine && !have.Mine)
            {
                have.Mine = true;
                have.Owner = owner;
                have.Mod = mod;
                Bind(owner, have.Key, +1);
            }
            return have;
        }
        var key = native ?? new CreatureControlNative.BodyKey
        {
            WorldEpoch = body.WorldEpoch, BodyGeneration = body.BodyGeneration, Entity = body.Entity.Value,
        };
        var lease = new Lease(handle, owner, key, mod, mine, last);
        Tracked[handle] = lease;
        if (mine) Bind(owner, key, +1);
        return lease;
    }

    // Called under Gate. Native owner retirement disposes of permanent movers.
    // Their managed waits still need cancellation, even without a temporary binding.
    // False when the mod is gone (a dead instance on the tick): nothing is subscribed on it (it would never run).
    private static bool WatchRetirement(ModContext? mod)
    {
        if (mod is null || Watched.Contains(mod)) return true;
        if (!mod.TryOnRetiring(() => Retire(mod))) return false;
        Watched.Add(mod);
        return true;
    }

    private static int Bind(ulong owner, CreatureControlNative.BodyKey key, int delta)
    {
        var k = (owner, key.WorldEpoch, key.BodyGeneration, key.Entity);
        Bindings.TryGetValue(k, out var n);
        n += delta;
        if (n <= 0) Bindings.Remove(k);
        else Bindings[k] = n;
        return n;
    }

    private static void DropBindingIfUnused(ulong owner, CreatureControlNative.BodyKey key)
    {
        bool unused;
        lock (Gate) unused = !Bindings.ContainsKey((owner, key.WorldEpoch, key.BodyGeneration, key.Entity));
        var t = CreatureControlNative.T;
        if (unused && t != null) t->ReleaseBody(owner, key);
    }

    private static void EnsureTick()
    {
        lock (Gate)
        {
            if (_tick is not null && _tickGeneration == ServiceTick.Generation) return;
            _tickGeneration = ServiceTick.Generation;
            _tick = ServiceTick.Add("kiln.creature_control leases", Poll);
        }
    }

    // The start of a step (tick thread, no mod context): what the broker did since. A change posts ControlChangedEvent,
    // completes the waits it answers, and a lease of this face that ended gives its binding back.
    private static void Poll(in TickInfo tick)
    {
        Volatile.Write(ref _simSeconds, _simSeconds + tick.ClockDelta / 60.0);
        var t = CreatureControlNative.T;
        if (t == null) return;
        // The broker owns retention and expiry (including world-end terminal states); keep no replay payload beyond it.
        if ((++_requestPolls & 31) == 0)
        {
            KeyValuePair<(ulong Owner, ulong Request), RetainedRequest>[] requests;
            lock (Gate) requests = [.. Requests];
            foreach (var request in requests)
                if (Query(t, request.Value.Lease) is null)
                    lock (Gate) Requests.Remove(request.Key);
        }
        Lease[] leases;
        lock (Gate)
        {
            if (Tracked.Count == 0) return;
            leases = [.. Tracked.Values];
        }
        var now = SimSeconds;
        foreach (var lease in leases)
        {
            var after = Query(t, lease.Handle) ?? Expired(lease.Last);
            ControlLeaseSnapshot? before;
            lock (Gate)
            {
                before = lease.Last;
                lease.Last = after;
            }
            if (!Same(before, after) && Events.HasSubscribers<ControlChangedEvent>())
                Events.Post(new ControlChangedEvent(before, after));
            if (after.IsTerminal && before is not { IsTerminal: true } && LeaseEnded is { } ended)
            {
                try { ended(after); }
                catch (Exception e) { Backend.Current.Log(0, LogLevel.Warn, $"kiln.creature_control: a lease-end handler threw: {e.Message}"); }
            }
            WatchFlight(lease, after, tick.Step);
            Answer(lease, after, now);
        }
    }

    private static void Answer(Lease lease, ControlLeaseSnapshot after, double now)
    {
        List<(Waiter, ControlLeaseResult)> done = [];
        bool drop;
        lock (Gate)
        {
            foreach (var w in lease.Waiters)
            {
                if (w.Kind == WaitKind.Active)
                {
                    if (after.CanDrive) done.Add((w, new ControlLeaseResult(true, null, after)));
                    else if (after.IsTerminal) done.Add((w, new ControlLeaseResult(false, after.Reason, after)));
                    else if (now >= w.Deadline)
                        done.Add((w, new ControlLeaseResult(false, $"timed out after the wait; the lease is kept ({after.State}: {after.Reason})", after)));
                }
                else if (after.IsTerminal)
                {
                    done.Add((w, Ended(after)));
                }
            }
            foreach (var (w, _) in done) lease.Waiters.Remove(w);
            drop = after.IsTerminal && lease.Waiters.Count == 0;
            if (drop) Tracked.Remove(lease.Handle);
        }
        foreach (var (w, r) in done) w.Source.TrySetResult(r);
        if (drop && lease.Mine)
        {
            int left;
            lock (Gate) left = Bind(lease.Owner, lease.Key, -1);
            var t = CreatureControlNative.T;
            if (left == 0 && t != null) t->ReleaseBody(lease.Owner, lease.Key);
        }
    }

    // The mod unloads: its leases are released (the broker restores their bodies), its waits end, and the bookkeeping
    // goes on without it until the leases have ended and their bindings are given back.
    private static void Retire(ModContext mod)
    {
        var t = CreatureControlNative.T;
        List<Waiter> ended = [];
        List<Lease> release = [];
        lock (Gate)
        {
            Watched.Remove(mod);
            foreach (var lease in Tracked.Values)
            {
                foreach (var w in lease.Waiters.Where(w => ReferenceEquals(w.Mod, mod)).ToList())
                {
                    lease.Waiters.Remove(w);
                    ended.Add(w);
                }
                if (ReferenceEquals(lease.Mod, mod))
                {
                    lease.Mod = null;
                    if (lease.Mine) release.Add(lease);
                }
            }
        }
        foreach (var lease in release)
            if (t != null && Game.IsTickThread) t->ReleaseControl(lease.Owner, lease.Handle);
        foreach (var w in ended) w.Source.TrySetCanceled();  // the mod's continuations do not run on its unload
    }

    // ---- helpers ----

    private static CreatureControlNative.Table* Table(string api)
    {
        var t = CreatureControlNative.T;
        if (t == null) throw Off(Caps.Service, "kiln.creature_control is not loaded");
        Services.RequireTickThread(api);
        return t;
    }

    private static KilnUnavailableException Off(string capability, string detail)
    {
        Caps.Rows.Ensure();
        return ServiceCaps.Unavailable(capability, detail);
    }

    private static void Check(int rc, string api)
    {
        switch (rc)
        {
            case CreatureControlNative.Ok: return;
            case CreatureControlNative.WrongThread: throw new InvalidOperationException($"{api} must be called on the tick thread");
            case CreatureControlNative.Unavailable: throw Off(Caps.Operational, $"{api}: kiln.creature_control answered unavailable");
            case CreatureControlNative.InvalidArgument: throw new ArgumentException($"{api}: the broker refused an argument");
            default: throw new InvalidOperationException($"{api}: kiln.creature_control answered {rc}");
        }
    }

    // The native owner of the caller ModContext.TryCaller answered: the mod's, or the facade's for Kiln's own call (no mod).
    // A late call never gets here: each member answers its "nothing" first.
    private static ulong OwnerOf(ModContext? mod) => mod is { Owner: not 0 } ? mod.Owner : FacadeOwner();

    private static ulong FacadeOwner()
    {
        if (_facadeOwner == 0) _facadeOwner = Backend.Current.OwnerCreate("kiln.creature_control.managed");
        return _facadeOwner != 0 ? _facadeOwner : 1;
    }

    // A late call's answers (code of a mod that already unloaded: its thread, a timer, an await): the refusal the broker
    // gives a retired owner.
    private const string LateReason = "the mod owner was retired";
    // as the broker says it (kiln.creature_control query_control)
    private const string NoLeaseReason =
        "ExpiredHandle: no such lease: it ended (its answer is kept for 10 minutes, less when a new lease needs its place), or it never was one";
    private static ControlLeaseResult LateLease => new(false, LateReason, null);

    private static bool StillThere(EntityRef body)
    {
        try
        {
            return body.IsAlive;
        }
        catch (KilnUnavailableException)
        {
            return true;  // no entity source to tell: the broker checks the id
        }
    }

    private static ControlRequestResult Refused(string reason) => new(false, reason, default, null);

    private static ControlLeaseResult Ended(ControlLeaseSnapshot s) =>
        s.State == ControlLeaseState.Released ? new ControlLeaseResult(true, null, s) : new ControlLeaseResult(false, s.Reason, s);

    private static ControlLeaseSnapshot? Query(CreatureControlNative.Table* t, ulong lease)
    {
        CreatureControlNative.State s = default;
        s.Size = (uint)sizeof(CreatureControlNative.State);
        if (t->QueryControl(0, lease, &s) != CreatureControlNative.Ok) return null;
        return s.Result == (uint)ControlResultCode.ExpiredHandle && s.WinningLease == 0 && s.TransitionSequence == 0 &&
               s.LeaseState == (uint)ControlLeaseState.Failed && s.RequestId == 0
            ? null
            : Convert(in s);
    }

    private static ControlLeaseSnapshot Expired(ControlLeaseSnapshot last) =>
        last with { State = ControlLeaseState.Failed, Result = ControlResultCode.ExpiredHandle, WinningLease = default, Reason = NoLeaseReason };

    private static bool Same(ControlLeaseSnapshot? a, ControlLeaseSnapshot b) =>
        a is not null && a.State == b.State && a.Result == b.Result && a.EffectiveRole == b.EffectiveRole &&
        a.WinningLease == b.WinningLease && a.TransitionSequence == b.TransitionSequence && a.ChangedMask == b.ChangedMask &&
        a.Reason == b.Reason;

    internal static ControlLeaseSnapshot Convert(in CreatureControlNative.State s) => new(
        new ControlBodyKey(s.Body.WorldEpoch, s.Body.BodyGeneration, new EntityId(s.Body.Entity)),
        new ControlLeaseId(s.Lease), new ControlLeaseId(s.WinningLease), new ControlRequestId(s.RequestId),
        (ControlRole)s.RequestedRole, (ControlRole)s.EffectiveRole, (ControlLeaseState)s.LeaseState, (ControlResultCode)s.Result,
        s.TransitionSequence, s.NoticeSequence, s.ChangedMask, CreatureControlNative.ReasonOf(in s));
}

/// <summary>Started by Kiln (ServiceTick.AutoStart) at its first service tick: the rows kiln.creature_control and
/// its operational rows say why they are off before a mod asks.</summary>
internal static class CreatureControlStartup
{
    static CreatureControlStartup() => CreatureControl.Caps.Rows.Ensure();
}
