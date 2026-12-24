// SPDX-License-Identifier: MIT
// /creature set <e> min-health <n> [refill] and /creature dummy (since 0.2.0-dev.32.37): a creature that takes damage (the
// hits land, with their numbers) but never goes below n health. Server side: an EntityHurtEvent handler filtered to the
// floored entities (kiln.combat holds only their hits) shares the health above the floor among pending hits. With refill,
// health goes back to maximum after damage leaves it at half or less, or at its floor. Dummies also hold the death
// decision for lethal non-hit losses. Session only, as the command's other changes. /creature reset ends it. A floor belongs to
// the creature it was set on (its id and spawn serial): it ends when that creature dies, is destroyed, or is gone from the
// world (ids are handed out again), and when the server world stops; no later entity with the same id inherits it.
using System.Globalization;

namespace Kiln;

internal static class HealthFloors
{
    private sealed record Floor(int Min, bool Refill, EntityRef Ref, EventSubscription Hurt, EventSubscription Settled,
        EventSubscription? Damaged, EventSubscription? Dying)
    {
        // The native listener builds the whole batch before any of its hits apply. Tick thread only.
        public ulong Batch;
        public int Spent;
    }

    private const int CheckSteps = 30;  // about 1.2 s on a dedicated server: floors are few, the check cheap

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, Floor> Floors = new();
    private static IDisposable? _tick, _deaths, _destroyed, _stopping;
    private static int _tickGeneration = -1;
    private static ulong _steps;

    /// <summary>The hit's amount that leaves at least <paramref name="min"/> health: unchanged when it does already, else
    /// what is above the floor (0 at or under it). An unknown health (-1) changes nothing.</summary>
    internal static int Clamp(int healthBefore, int amount, int min)
    {
        if (healthBefore < 0 || healthBefore - amount >= min) return amount;
        return Math.Max(0, healthBefore - min);
    }

    /// <summary>A refilling floor puts the health back once a hit leaves it at half its maximum or less (or at the floor).</summary>
    internal static bool NeedsRefill(int healthAfter, int max, int min) => healthAfter <= min || (max > 0 && healthAfter <= max / 2);

    internal const int TestedMaxHealth = 1_000_000_000;

    /// <summary><c>max-health</c>'s value: a number, or <c>xN</c> (N times the creature's own maximum).</summary>
    internal static int MaxHealthTarget(string value, int natural)
    {
        value = value.Trim();
        if (value.StartsWith('x') || value.StartsWith('X'))
        {
            var f = double.Parse(value[1..], CultureInfo.InvariantCulture);
            if (!double.IsFinite(f) || !(f > 0) || natural <= 0) throw new FormatException($"max-health {value}: a factor above 0 of a known maximum ({natural})");
            var scaled = Math.Round(natural * f, MidpointRounding.AwayFromZero);
            if (!double.IsFinite(scaled) || scaled > int.MaxValue)
                throw new FormatException($"max-health {value}: result exceeds the 32-bit health limit ({int.MaxValue})");
            var target = scaled < 1 ? 1 : (int)scaled;
            if (target > TestedMaxHealth)
                Backend.Current.Log(0, LogLevel.Warn,
                    $"kiln.creatures: /creature set max-health target {target} exceeds the tested 1,000,000,000 maximum; extreme values may overflow game damage or UI math");
            return target;
        }
        var n = int.Parse(value, CultureInfo.InvariantCulture);
        if (n < 1) throw new FormatException($"max-health {n}: must be at least 1");
        if (n > TestedMaxHealth)
            Backend.Current.Log(0, LogLevel.Warn,
                $"kiln.creatures: /creature set max-health target {n} exceeds the tested 1,000,000,000 maximum; extreme values may overflow game damage or UI math");
        return n;
    }

    internal static (int Min, bool Refill)? Of(EntityId e)
    {
        lock (Gate) return Floors.TryGetValue(e.Value, out var f) ? (f.Min, f.Refill) : null;
    }

    internal static void Set(EntityId e, int min, bool refill) => Set(e, min, refill, default);

    // A training dummy also survives lethal health changes that have no pending hit. Check before spawning a group.
    internal static void RequireDummy()
    {
        if (!Combat.EnsureListener() || Combat.Status is not { Health: true, Hits: true })
            throw new CommandException("a training dummy requires combat health and hit events");
        DeathDecisions.Ensure();
        if (EventProducers.Off(typeof(EntityDyingEvent)) is { } off) throw new CommandException(off.Message);
    }

    internal static void SetDummy(EntityRef body)
    {
        if (!body.HasSerial) throw new InvalidOperationException($"no spawn serial for dummy {body.Id}");
        Set(body.Id, 1, refill: true, body);
    }

    private static void Set(EntityId e, int min, bool refill, EntityRef body)
    {
        if (e.IsNone) throw new ArgumentException("no entity");
        if (e.IsPlayer) throw new ArgumentException($"{e} is a player: a health floor is for creatures");
        // This command runs as Kiln. A capability-row startup or a catch-all listener may have loaded Combat
        // without starting its native listener, and a command has no mod context to trigger Combat.Used.
        if (!Combat.EnsureListener()) throw new InvalidOperationException("combat hit events are unavailable");
        var dummy = !body.IsNone;
        var identity = dummy ? body : RefOf(e);
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own: the mod that registered /creature unloading does not take it away
        EventSubscription? hurt = null, settled = null, damaged = null, dying = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            var filter = EventFilter.ForEntity(e);
            // ForEntity also selects attacks BY the creature. Only process its own target once, even when two
            // floored creatures are involved in a single hit.
            if (dummy) dying = Events.On<EntityDyingEvent>(OnDying, filter, EventPriority.Lowest, receiveCanceled: true);
            hurt = Events.On<EntityHurtEvent>(h => { if (h.Target == e) OnHurt(h); }, filter, EventPriority.Lowest);
            settled = Events.On<EntityHurtEvent>(h => { if (h.Target == e) OnSettled(h); }, filter, EventPriority.Monitor, receiveCanceled: true);
            if (refill) damaged = Events.On<EntityDamagedEvent>(h => { if (h.Target == e) OnDamaged(h); }, filter, EventPriority.Lowest);
            EnsureHooks();
            Clear(e);
            lock (Gate) Floors[e.Value] = new Floor(min, refill, identity, hurt, settled, damaged, dying);
        }
        catch
        {
            hurt?.Dispose();
            settled?.Dispose();
            damaged?.Dispose();
            dying?.Dispose();
            throw;
        }
        finally { ModContext.CurrentMod = outer; }
    }

    /// <summary>The entity's id with its spawn serial, so that a later entity with the same id is told apart (none when no
    /// entity source gives serials: then only the id's existence is checked).</summary>
    private static EntityRef RefOf(EntityId e)
    {
        try { return EntityRef.Of(e); }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return EntityRef.None; }
    }

    /// <summary>Whether the id still names the creature the floor was set on.</summary>
    private static Floor? Live(EntityId e)
    {
        Floor? f;
        lock (Gate) if (!Floors.TryGetValue(e.Value, out f)) return null;
        try
        {
            if (f.Ref.HasSerial ? f.Ref.IsAlive : World.Exists(e)) return f;
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException)
        {
            return null; // identity temporarily unavailable: no writes or decisions until it can be checked
        }
        Clear(e);
        return null;
    }

    internal static bool Clear(EntityId e)
    {
        Floor? f;
        lock (Gate) if (!Floors.Remove(e.Value, out f)) return false;
        f.Hurt.Dispose();
        f.Settled.Dispose();
        f.Damaged?.Dispose();
        f.Dying?.Dispose();
        return true;
    }

    /// <summary>/creature reset: the floor, Kiln's max-health raise and god mode the command set. A note for the reply of
    /// what ended. The raise and the god mode are held by the command's own owner: another mod's hold on the same creature is
    /// not released (the note says nothing of it). Never a player.</summary>
    internal static string Reset(EntityId e)
    {
        var notes = new List<string>();
        if (Clear(e)) notes.Add("min-health off");
        if (e.IsPlayer) return notes.Count > 0 ? $"; {string.Join(", ", notes)}" : "";
        try
        {
            if (Combat.GetMaxHealth(e) is { Ok: true, Bonus: > 0 } before
                && Combat.ReleaseMaxHealth(e) is { Ok: true } after && after.Bonus < before.Bonus)
                notes.Add("max-health released");
        }
        catch (KilnUnavailableException) { }
        try
        {
            if (Combat.GetHealth(e) is { Invulnerable: true })
            {
                Combat.SetInvulnerable(e, false);
                if (Combat.GetHealth(e) is { Invulnerable: false }) notes.Add("invulnerable off");
            }
        }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { }
        return notes.Count > 0 ? $"; {string.Join(", ", notes)}" : "";
    }

    private static void OnHurt(EntityHurtEvent h)
    {
        if (Live(h.Target) is not { } f) return;
        if (f.Batch != Combat.HitBatch)
        {
            f.Batch = Combat.HitBatch;
            f.Spent = 0;
        }
        // The preceding batch's damage events run first. A refill there can already have changed the value
        // the native listener copied into this batch's HealthBefore.
        var health = Combat.GetHealth(h.Target);
        var before = health?.Current ?? h.HealthBefore;
        if (f.Dying != null && health is { } now) before = RefillIfLow(h.Target, f, now);
        if (before < 0) return;
        var amount = Clamp(Math.Max(0, before - f.Spent), h.Amount, f.Min);
        f.Spent += amount;
        h.FloorReservation = amount;
        if (amount != h.Amount) h.Amount = amount;
    }

    private static void OnSettled(EntityHurtEvent h)
    {
        if (h.FloorReservation is not { } reserved) return;
        Floor? f;
        lock (Gate) if (!Floors.TryGetValue(h.Target.Value, out f)) return;
        // Another Lowest handler (e.g. a reloaded mod) may run after the floor. Only spend the final amount.
        f.Spent -= reserved - (h.Canceled ? 0 : h.Amount);
        // Already at the floor: a zero-damage hit may have no landed event. Refill after the decision.
        if (!h.Canceled && reserved == 0 && h.OriginalAmount > 0 && f.Refill && ReferenceEquals(Live(h.Target), f) &&
            Combat.GetHealth(h.Target) is { } now && now.Current <= f.Min)
            RefillIfLow(h.Target, f, now);
    }

    private static void OnDamaged(EntityDamagedEvent h)
    {
        // Refill from the actual loss. A pending hit may still be canceled, merged, or delayed by the conclusion.
        if (h.Amount <= 0 || Live(h.Target) is not { Refill: true } f) return;
        if (Combat.GetHealth(h.Target) is { } now) RefillIfLow(h.Target, f, now);
    }

    private static int RefillIfLow(EntityId e, Floor f, Health now)
    {
        if (now.Dead || now.Current <= 0 || now.Current >= now.Max || !NeedsRefill(now.Current, now.Max, f.Min))
            return now.Current;
        try { return Combat.SetHealth(e, now.Max); }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return now.Current; }
    }

    private static void OnDying(EntityDyingEvent d)
    {
        // A direct health loss (e.g. a burn), or damage changed after our handler, may still reach the game's
        // death boundary. Only /creature dummy holds this decision. An ordinary min-health floor protects hits only.
        if (Live(d.Entity) is not { Dying: not null }) return;
        d.SurvivalHealth = d.MaximumHealth > 0 ? d.MaximumHealth : 1;
        d.Cancel();
    }

    private static void EnsureHooks()
    {
        lock (Gate)
        {
            // A mod reacting to the notification may spawn and protect another body with the same id.
            _deaths ??= Events.OnBeforeMods<EntityDeathEvent>(static e => Clear(e.Victim));
            _destroyed ??= Events.OnBeforeMods<EntityDestroyedEvent>(static e => Clear(e.Entity));
            _stopping ??= Events.On<ServerStoppingEvent>(static _ => ClearAll(), EventPriority.Monitor);
            if (_tick is not null && _tickGeneration == ServiceTick.Generation) return;
            _tickGeneration = ServiceTick.Generation;
            _tick = ServiceTick.Add("kiln creature health floors", static (in TickInfo _) => Pump());
        }
    }

    /// <summary>The server world stops (a hosted session ends): no floor outlives it, the next world's ids are new.</summary>
    internal static void ClearAll()
    {
        uint[] ids;
        lock (Gate) ids = [.. Floors.Keys];
        foreach (var id in ids) Clear(new EntityId(id));
        ReleaseHooks(); // a world stop may be the last tick
    }

    // with no floor left, nothing stays subscribed (no tick, no handler that holds a hit for a step)
    private static void ReleaseHooks()
    {
        IDisposable?[] off;
        lock (Gate)
        {
            if (Floors.Count > 0) return;
            off = [_tick, _deaths, _destroyed, _stopping];
            _tick = _deaths = _destroyed = _stopping = null;
        }
        foreach (var d in off) d?.Dispose();
    }

    private static void Pump()
    {
        uint[] check;
        lock (Gate)
        {
            if (Floors.Count > 0 && ++_steps % CheckSteps != 0) return;
            check = [.. Floors.Keys];
        }
        foreach (var id in check)
        {
            var e = new EntityId(id);
            // A non-hit loss has no damage event. Recover a low dummy even if it is no longer being hit.
            if (Live(e) is { Dying: not null } f && Combat.GetHealth(e) is { } now) RefillIfLow(e, f, now);
        }
        ReleaseHooks();
    }
}

/// <summary>What /creature despawn dead and spawned pick (since 0.2.0-dev.32.37): never a player.</summary>
internal static class Despawn
{
    /// <summary>The corpses among creatures found near: dead, or at 0 health.</summary>
    internal static List<EntityId> Dead(IEnumerable<(EntityId Entity, Health? Health)> near) =>
        near.Where(x => !x.Entity.IsPlayer && x.Health is { } h && (h.Dead || (h.Max > 0 && h.Current <= 0)))
            .Select(x => x.Entity).Distinct().ToList();

    /// <summary>The live creatures Kiln.Spawn tracks (what commands and mods spawned) within the radius: not the items,
    /// props and buildings it tracks too.</summary>
    internal static List<EntityId> Spawned(IEnumerable<(EntityId Entity, bool IsLive, WorldPosition Position, bool IsCreature)> tracked, WorldPosition at, double radius) =>
        tracked.Where(t => t.IsLive && t.IsCreature && !t.Entity.IsNone && !t.Entity.IsPlayer && t.Position.DistanceTo(at) <= radius)
            .Select(t => t.Entity).Distinct().ToList();
}
