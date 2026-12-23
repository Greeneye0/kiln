// SPDX-License-Identifier: MIT
// A pet's leases on its body from kiln.creature_control (19d §4.3, §5.2, §5.3), under Kiln.Pets' own service owner. Pets
// is the broker's client, never a second owner of the body's AI or SteeringAgent: a new body is prepared under a PetStay
// lease (its AI held off, its current action finished, the body ready) and is the pet's only once the same owner's
// atomic replacement to the final base role (PetFollow, or EngineGuard for that movement mode) is Active. Orders move the
// base lease (Follow <-> Stay) or add a PetCombat lease above it; a rider's Ridden lease (another owner) preempts them and
// the broker resumes the base lease after the ride; a lease of ours that ends without our asking is lost control.
// A body nobody is near is not ready for gameplay, and the broker grants an input lease on a ready body only. So an order
// that takes another lease waits here while the body is not ready: nothing moves, the lease it has goes on holding the body,
// and the newest order is carried out once the body is ready. A base lease whose turn comes while nobody is near (the body
// slept just after the order, a ride or a fight ended) waits in the broker, which holds the body, its AI off, for as long as
// that takes: the pets' base leases ask for that (else such an entry fails after 5 s, as every other owner's does).
namespace Kiln;

internal sealed class PetControl
{
    internal const string Service = "kiln.pets";
    /// <summary>How often an order that waits for its body looks at it again (seconds of the pets' clock).</summary>
    internal const double LookSeconds = 1;
    /// <summary>When a waiting order is first logged again (seconds); then after twice the time, and so on.</summary>
    internal const double SayAgainSeconds = 60;
    // what a Pending lease's reason says while it waits for somebody near the body (kiln.creature_control's lease.cpp)
    private const string Asleep = "the body is not ready for gameplay";
    // what a Preempted base lease's reason says under the pet's own fight: also for the step in which that fight just ended
    private const string OwnFight = "a PetCombat lease holds the body";

    private readonly HashSet<ulong> _ours = [];   // leases this pet ended itself (released or replaced): their end is no loss
    private ControlLeaseSnapshot? _lastBase, _lastCombat;
    private PetOrder _order = PetOrder.Follow;   // the newest order asked
    private ControlRole _follow;                 // the base role a Follow takes
    private PetOrder? _wanted;                   // ... while it waits here for a ready body
    private bool _waiting;                       // an order waits, here or in the broker, until it is carried out
    private double _lookAt, _waitsSince, _sayAt;
    private bool _refused;                       // the waiting order's lease was refused at the last look (asked again)
    private bool _ready = true;                  // the body's readiness as looked at last, at _readyAt
    private double _readyAt;

    private PetControl(EntityRef body, ControlRequestResult first)
    {
        Body = body;
        Base = first.Lease;
        BaseRole = ControlRole.PetStay;
        Key = first.Initial!.Body;
    }

    public EntityRef Body { get; }
    /// <summary>The pet, for the log.</summary>
    public PetId Pet { get; init; }
    public ControlBodyKey Key { get; }
    /// <summary>The base lease: PetStay, PetFollow or EngineGuard.</summary>
    public ControlLeaseId Base { get; private set; }
    public ControlRole BaseRole { get; private set; }
    /// <summary>The PetCombat lease while the pet attacks; none otherwise.</summary>
    public ControlLeaseId Combat { get; private set; }
    /// <summary>The final base role was granted: the body is the pet's.</summary>
    public bool Prepared { get; private set; }
    /// <summary>What the newest order is doing, as the last order or look found it.</summary>
    public PetOrderState OrderState { get; private set; }

    /// <summary>Takes the preparation lease (PetStay) on a new body. Tick thread; the caller checked creature_control.</summary>
    public static PetControl? Prepare(EntityRef body, out string? reason, PetId pet = default)
    {
        ControlRequestResult r;
        try { r = CreatureControl.AcquireAs(Service, null, body, ControlRole.PetStay); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            reason = $"ControlRefused: {e.Message}";
            return null;
        }
        if (!r.Ok || r.Initial is null)
        {
            reason = $"ControlRefused: {r.Reason}";
            return null;
        }
        reason = null;
        return new PetControl(body, r) { Pet = pet };
    }

    /// <summary>The base role a Follow order takes for a definition.</summary>
    public static ControlRole FollowRole(PetDefinition d) => d.Movement.Mode == PetMovementMode.EngineGuard ? ControlRole.EngineGuard : ControlRole.PetFollow;

    /// <summary>The preparation: Pending until the PetStay lease is Active, then the replacement to <paramref name="final"/>
    /// is asked once, then Pending until that lease is Active (Ready). A lease that ends meanwhile fails it.</summary>
    public PetBodyPoll PollPreparation(ControlRole final, out string? reason)
    {
        reason = null;
        if (Prepared) return PetBodyPoll.Ready;
        var s = CreatureControl.Inspect(Base);
        if (s is null)
        {
            reason = "ControlLost: the preparation lease expired";
            return PetBodyPoll.Failed;
        }
        if (s.IsTerminal)
        {
            reason = $"ControlFailed: {s.Reason}";
            return PetBodyPoll.Failed;
        }
        if (!CreatureControl.CanDriveNow(Base)) return PetBodyPoll.Pending;
        if (BaseRole != final)
        {
            if (!Replace(final, out reason)) return PetBodyPoll.Failed;
            return PetBodyPoll.Pending;
        }
        // the body is the pet's now; its base lease is reported by the next Changes() as first seen (PetControlChangedEvent
        // with Before null), not recorded here unreported
        Prepared = true;
        _follow = final;
        OrderState = PetOrderState.CarriedOut;
        return PetBodyPoll.Ready;
    }

    private bool Replace(ControlRole role, out string? reason)
    {
        var old = Base;
        ControlRequestResult r;
        try { r = CreatureControl.AcquireAs(Service, null, Body, role, waitForReady: true); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            reason = $"ControlRefused: {e.Message}";
            return false;
        }
        if (!r.Ok)
        {
            reason = $"ControlRefused: {r.Reason}";
            return false;
        }
        // the same owner's next base role replaced the old one atomically (Released, Replaced): its end is ours
        _ours.Add(old.Value);
        Base = r.Lease;
        BaseRole = role;
        reason = null;
        return true;
    }

    /// <summary>An order's lease: Follow and Stay move the base lease (a PetCombat lease is released), Attack adds a
    /// PetCombat lease above it. Admission only; during a ride the new lease waits Preempted. While the body is not ready
    /// for gameplay an order that takes another lease waits here instead (true: it is taken), see <see cref="Lost"/>.</summary>
    public bool SetOrder(PetOrder order, ControlRole follow, out string? reason)
    {
        reason = null;
        _follow = follow;
        if (Prepared && NeedsLease(order) && !GamePetWorld.BodyReady(Body.Id))
        {
            _wanted = _order = order;
            _refused = false;
            Waits();
            Look();
            return true;
        }
        if (!Apply(order, out reason)) return false;   // refused: the order before stays, also one that waits
        _order = order;
        _wanted = null;
        Look();
        return true;
    }

    /// <summary>A brain pet's order (<see cref="PetMovementMode.Brain"/>): it moves no lease, its brain reads it. Noted for
    /// <see cref="OrderState"/>: a Stay is done on a body nobody is near, too.</summary>
    public void Noted(PetOrder order)
    {
        _order = order;
        Look();
    }

    // ---- what the order is doing (PetSnapshot.OrderState) ----

    private void Look()
    {
        _readyAt = 0;   // the leases moved: the body's readiness is looked at again
        Look(Base.Value != 0 ? CreatureControl.Inspect(Base) : null, Combat.Value != 0 ? CreatureControl.Inspect(Combat) : null);
    }

    // the order's lease is the pet's PetCombat lease while it has one, else its base lease
    private void Look(ControlLeaseSnapshot? held, ControlLeaseSnapshot? combat) => OrderState = StateOf(Combat.Value != 0 ? combat : held);

    private PetOrderState StateOf(ControlLeaseSnapshot? lease)
    {
        if (lease is null) return PetOrderState.Starting;
        // a higher lease holds the body: a rider's
        if (lease.State == ControlLeaseState.Preempted)
            return lease.Reason.Contains(OwnFight, StringComparison.Ordinal) ? PetOrderState.Starting : PetOrderState.WaitingUnderRide;
        if (_wanted is not null) return _refused ? PetOrderState.Starting : PetOrderState.WaitingForBody;
        if (lease.State != ControlLeaseState.Active)
            return lease.Reason.Contains(Asleep, StringComparison.Ordinal) ? PetOrderState.WaitingForBody : PetOrderState.Starting;
        // a lease granted before the body slept is still Active, and nothing moves it: only a Stay is done there
        return _order == PetOrder.Stay || Ready() ? PetOrderState.CarriedOut : PetOrderState.WaitingForBody;
    }

    private bool Ready()
    {
        var now = GamePetWorld.Clock;
        if (now >= _readyAt)
        {
            _readyAt = now + LookSeconds;
            _ready = GamePetWorld.BodyReady(Body.Id);
        }
        return _ready;
    }

    // the order takes another lease than the one that holds the body. Not in a fight: one that goes on needs none, and one
    // that ends does so at once, wherever the pet is (the base lease under it waits in the broker, the game's AI off)
    private bool NeedsLease(PetOrder order) => Combat.Value == 0 && (order == PetOrder.Attack || BaseFor(order) != BaseRole);

    private ControlRole BaseFor(PetOrder order) => order == PetOrder.Stay ? ControlRole.PetStay : _follow;

    private bool Apply(PetOrder order, out string? reason)
    {
        reason = null;
        if (order == PetOrder.Attack)
        {
            if (Combat.Value != 0 && CreatureControl.Inspect(Combat) is { IsTerminal: false }) return true;
            ControlRequestResult r;
            try { r = CreatureControl.AcquireAs(Service, null, Body, ControlRole.PetCombat); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                reason = $"ControlRefused: {e.Message}";
                return false;
            }
            if (!r.Ok)
            {
                reason = $"ControlRefused: {r.Reason}";
                return false;
            }
            Combat = r.Lease;
            return true;
        }
        // the base lease first: a refusal leaves a fight as it was
        var want = BaseFor(order);
        if ((want != BaseRole || CreatureControl.Inspect(Base) is not { IsTerminal: false }) && !Replace(want, out reason)) return false;
        EndCombat();
        return true;
    }

    private void Waits()
    {
        var now = GamePetWorld.Clock;
        _lookAt = now + LookSeconds;
        if (_waiting) return;
        _waiting = true;
        _waitsSince = now;
        _sayAt = now + SayAgainSeconds;
        PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {Pet}: its {_order} order waits, its body is not ready (no player near it)");
    }

    // a waiting order, once the body is ready: its lease is asked, or the one that waited in the broker is through. True:
    // the pet's leases changed
    private bool CarryOut(ControlLeaseSnapshot held)
    {
        var now = GamePetWorld.Clock;
        if (now >= _sayAt)
        {
            _sayAt = _waitsSince + 2 * (now - _waitsSince);
            PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {Pet}: its {_order} order still waits after {(now - _waitsSince) / 60:0} min, its body is not ready (no player near it)");
        }
        var order = _wanted;
        if (order is { } wanted)
        {
            if (now < _lookAt) return false;
            _lookAt = now + LookSeconds;
            if (NeedsLease(wanted) && !GamePetWorld.BodyReady(Body.Id))
            {
                _refused = false;
                return false;
            }
            _refused = !Apply(wanted, out _);
            if (_refused) return false;   // refused for now (a full queue): the next look asks again
            _wanted = null;
        }
        else if (held.State == ControlLeaseState.Pending) return false;
        var moved = order is not null;
        _waiting = false;
        PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: pet {Pet}: its body is ready, the {_order} order is carried out");
        return moved;
    }

    public void EndCombat()
    {
        if (Combat.Value == 0) return;
        _ours.Add(Combat.Value);
        CreatureControl.ReleaseNow(Combat);
        Combat = default;
    }

    /// <summary>The follower's authority, checked right before each write (never cached).</summary>
    public bool CanDrive => Prepared && CreatureControl.CanDriveNow(Base);

    /// <summary>The follower may put the body next to its owner: it drives it, or the base lease waits for somebody near the
    /// body (the broker holds it, its AI off, and no rider has it). No input is written then.</summary>
    public bool CanPut => CanDrive || (_waiting && !_ours.Contains(Base.Value) && CreatureControl.Inspect(Base) is { State: ControlLeaseState.Pending });

    /// <summary>The PetCombat lease is the body's Active winner (the game's AI fights).</summary>
    public bool Fighting => Combat.Value != 0 && CreatureControl.CanDriveNow(Combat);

    /// <summary>The role that holds the body now (Ridden during a ride; Quarantine once quarantined).</summary>
    public ControlRole Effective => CreatureControl.Inspect(Base)?.EffectiveRole ?? ControlRole.None;

    /// <summary>The leases' look of each step. A lease of ours that ended without our asking (the broker failed it, the
    /// world or the body ended) is lost control: why; else null, and an order that waited is carried out once it can be.</summary>
    public string? Lost()
    {
        ControlLeaseSnapshot? held = null, combat = null;
        foreach (var lease in new[] { Base, Combat })
        {
            if (lease.Value == 0 || _ours.Contains(lease.Value)) continue;
            var s = CreatureControl.Inspect(lease);
            if (s is null) return "ControlLost: the lease expired";
            if (s.IsTerminal) return $"ControlFailed: {s.Result}: {s.Reason}";
            if (lease == Base) held = s;
            else combat = s;
        }
        if (!Prepared || held is null) return null;   // still being made, or on its way out
        if (!_waiting && held.State == ControlLeaseState.Pending && held.Reason.Contains(Asleep, StringComparison.Ordinal)) Waits();
        if (_waiting && CarryOut(held)) Look();
        else Look(held, combat);
        return null;
    }

    /// <summary>The leases' changes since the last call (PetControlChangedEvent).</summary>
    public IEnumerable<(ControlLeaseSnapshot? Before, ControlLeaseSnapshot After)> Changes()
    {
        var b = Base.Value != 0 ? CreatureControl.Inspect(Base) : null;
        if (b is not null && !Same(_lastBase, b))
        {
            yield return (_lastBase, b);
            _lastBase = b;
        }
        var c = Combat.Value != 0 ? CreatureControl.Inspect(Combat) : null;
        if (c is not null && !Same(_lastCombat, c))
        {
            yield return (_lastCombat, c);
            _lastCombat = c;
        }
    }

    private static bool Same(ControlLeaseSnapshot? a, ControlLeaseSnapshot b) =>
        a is not null && a.Lease == b.Lease && a.State == b.State && a.Result == b.Result && a.EffectiveRole == b.EffectiveRole &&
        a.WinningLease == b.WinningLease && a.TransitionSequence == b.TransitionSequence;

    /// <summary>Latches the body's quarantine: every lease loses authority at once (also a rider's), its root is denied, and
    /// the broker retires its rows once the body is gone. Our leases end there: their end is ours.</summary>
    public bool Quarantine(uint cause)
    {
        _ours.Add(Base.Value);
        if (Combat.Value != 0) _ours.Add(Combat.Value);
        return CreatureControl.QuarantineBody(Key, cause);
    }

    /// <summary>Releases every lease of the pet (a staging body that never became the pet).</summary>
    public void Release()
    {
        EndCombat();
        if (Base.Value == 0) return;
        _ours.Add(Base.Value);
        CreatureControl.ReleaseNow(Base);
    }

    /// <summary>The broker's quarantine cause for a pet's reason to retire its body (19d §4.3): 1-4 a semantic down, 5-9 a
    /// voluntary teardown.</summary>
    public static uint CauseOf(PetChangeCause cause, bool release = false) => cause switch
    {
        PetChangeCause.NativeLethal => 1,
        PetChangeCause.ProtectionLost => 2,
        PetChangeCause.Control => 3,
        PetChangeCause.BodyLost => 4,
        PetChangeCause.Logout or PetChangeCause.Unload => 7,
        PetChangeCause.WorldEnd => 9,
        _ => release ? 6u : 5u,
    };
}
