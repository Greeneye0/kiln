// SPDX-License-Identifier: MIT
// IPetWorld in a game: owners from kiln.players and Kiln.Saves' character keys, bodies through kiln.spawn (a game creature,
// transient: never written to the save) or kiln.creatures (a creature block's variant), placement through kiln.queries'
// voxel ground. Kiln translates the creature's Kiln id to its template here and nowhere else.
using System.Globalization;

namespace Kiln;

internal sealed partial class GamePetWorld : IPetWorld
{
    private ulong _generations;
    private readonly Dictionary<ulong, PetBody> _live = [];   // bodies made and not yet retired, by generation
    private static double _seconds;

    public ulong WorldEpoch => Lifecycle.IsServerRunning ? (ulong)Lifecycle.ServerSession : 0;
    public ulong Step => ServiceTick.Step;

    /// <summary>Seconds of the game's own 60 Hz world clock, as kiln.creature_control's waits count them: a step adds what
    /// the game's clock advanced in it (2 to 4 of its ticks on a dedicated server, which steps 15 to 25 times a second,
    /// never 60). A paused world's clock stands still (a hosting client in its menu); after a stall it catches up in the
    /// next step. The same for every GamePetWorld; it holds between steps.</summary>
    public double Now => Volatile.Read(ref _seconds);

    /// <summary><see cref="Now"/> without a world (the same clock).</summary>
    internal static double Clock => Volatile.Read(ref _seconds);

    /// <summary>kiln.pets' service tick, before the roster's step (tick thread).</summary>
    internal static void Advance(in TickInfo tick) => Volatile.Write(ref _seconds, _seconds + tick.ClockDelta / 60.0);

    public bool CanMakeBodies(out string reason)
    {
        if (!Lifecycle.IsServerRunning) { reason = "WorldNotRunning: no server world runs here"; return false; }
        if (!Spawn.Available || !Spawn.WorldRunning) { reason = "SpawnUnavailable: kiln.spawn cannot make bodies here"; return false; }
        if (!Capabilities.Is("creature_control")) { reason = "ControlUnavailable: the creature control broker takes no new leases (creature_control is off)"; return false; }
        if (!Creatures.Available) { reason = "CreaturesUnavailable: kiln.creatures is not loaded"; return false; }
        reason = "";
        return true;
    }

    public PetOwner? Owner(PlayerRef who, out string? reason)
    {
        reason = null;
        if (who.IsNone)
        {
            reason = "NoOwner: no player";
            return null;
        }
        Player? p = null;
        try { p = !who.Entity.IsNone ? Players.Find(who.Entity.Id) : Players.FindPerson(who); }
        catch (NotSupportedException) { /* no kiln.players */ }
        if (p is not { InGame: true })
        {
            reason = "OwnerOffline: the owner is not in game";
            return null;
        }
        var o = OwnerOf(p);
        if (o is null) reason = "NoCharacter: the owner's character id is not known on this build (account-only players cannot own pets)";
        return o;
    }

    public PetOwner? OnlineOwner(CharacterKey key)
    {
        if (!Players.Available || key.IsNone || key.IsAccountOnly) return null;
        foreach (var p in Players.All)
            if (p.InGame && CharacterData.KeyOf(p.Entity) == key) return OwnerOf(p, key);
        return null;
    }

    public IReadOnlyList<PetOwner> OnlineOwners()
    {
        if (!Players.Available) return [];
        var list = new List<PetOwner>();
        FillOnlineOwners(list);
        return list;
    }

    internal void FillOnlineOwners(List<PetOwner> target)
    {
        target.Clear();
        if (!Players.Available) return;
        foreach (var p in Players.All)
            if (p.InGame && OwnerOf(p) is { } o) target.Add(o);
    }

    private static PetOwner? OwnerOf(Player p)
    {
        var key = CharacterData.KeyOf(p.Entity);
        if (key.IsNone || key.IsAccountOnly) return null;
        return OwnerOf(p, key);
    }

    private static PetOwner OwnerOf(Player p, CharacterKey key)
    {
        var level = 0;
        try { level = Creatures.Available ? Creatures.Of(p.Entity).Level : 0; }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException) { }
        EntityRef entity;
        try { entity = EntityRef.Of(p.Entity); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException) { entity = new EntityRef(p.Entity, 0); }
        if (entity.IsNone) entity = new EntityRef(p.Entity, 0);
        return new PetOwner(key, entity, p.Position ?? default, level, ((ulong)p.Handle << 32) ^ p.JoinedStep);
    }

    // ---- placement (package 4 refines it: footprint samples, clearance, settling) ----

    public WorldPosition? SafeGround(WorldPosition near, double minRadius, double maxRadius, PetDefinition definition, PetCreatureInfo? creature, EntityId owner, PlacementSearch? search = null) =>
        PetPlacement.Find(near, minRadius, maxRadius, definition, creature, owner, search: search);

    // ---- bodies ----

    /// <summary>A body's broker leases (GamePetMover reads the authority through it) and its pet's definition id (its
    /// orders are that definition's mod's changes).</summary>
    internal interface IHasControl
    {
        PetControl? Control { get; }
        string Definition { get; }
    }

    private sealed class BodyTag : IHasControl
    {
        public double HealthFraction = 1;
        public bool HealthSet;
        public int MaxTries;
        // its side before it was the players' (given back when it is let go); a taken creature's level and scale too
        public Faction? FormerFaction;
        public int? FormerLevel;
        public float? FormerScale;
        public PetBodyRequest Request = null!;
        public PetControl? Control { get; set; }
        public string Definition => Request.Definition.Id;
        public bool Quarantined;
        public ulong QuarantinedAt;
        public bool BrainStarted;
        public bool PoseWarned, RetireWarned;
    }

    public PetBody? CreateBody(PetBodyRequest request, out string? reason) => Make(request, decor: false, out reason);

    // a downed pet's decorative body (PetDownedOutcome.Body): the same spawn, bound to the broker (its PetStay lease: AI off,
    // no SteeringAgent, never replaced) and to the native guard as Staging (invulnerable and harmless, never activated),
    // but on no side (Environment: nothing targets it)
    public PetBody? CreateDecor(PetBodyRequest request, out string? reason) => Make(request, decor: true, out reason);

    public bool HoldDecor(PetBody decor)
    {
        if (decor.WorldEpoch != WorldEpoch || !Spawn.Exists(decor.Entity.Id)) return false;
        if (Tag(decor).Control is not { } c) return false;
        try
        {
            if (!GamePetMover.Hold(decor.Entity.Id, c.Base, GamePetMover.DeadState) && !Tag(decor).PoseWarned)
            {
                Tag(decor).PoseWarned = true;
                PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: decorative body {decor}: this build's ActorInput.defaultAnimationStateId is not known; it lies still in its idle pose");
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException) { }
        return true;
    }

    private PetBody? Make(PetBodyRequest request, bool decor, out string? reason)
    {
        reason = null;
        if (!CanMakeBodies(out var off))
        {
            reason = off;
            return null;
        }
        // the body's changes in kiln.creatures are its defining mod's, as every creature change is a mod's (this step runs
        // no mod's code)
        if (PetsRuntime.DefiningMod(request.Definition.Id) is not { } definer)
        {
            reason = $"BodyRefused: no loaded mod defines {request.Definition.Id} (a body's faction, level and scale are its defining mod's changes)";
            return null;
        }
        EntityId e;
        try
        {
            if (request.Creature.Variant is { } variant)
            {
                var t = Creatures.Spawn(variant, request.Position, 0, new CreatureSpawnOptions { Tag = "kiln.pets", Flags = SpawnFlags.Transient });
                if (!t.IsCompleted)
                {
                    reason = "SpawnRefused: the creature block's body did not spawn at once";
                    return null;
                }
                if (t.IsFaulted)
                {
                    reason = $"SpawnRefused: {t.Exception?.GetBaseException().Message}";
                    return null;
                }
                e = t.Result;
            }
            else
            {
                var r = Spawn.TryEntity(request.Creature.Template, request.Position, 0,
                    new SpawnOptions { Tag = "kiln.pets", Level = request.Level, Flags = SpawnFlags.Transient });
                if (!r.Ok)
                {
                    reason = $"SpawnRefused: {r.Reason}";
                    return null;
                }
                e = r.Entity.Id;
            }
        }
        catch (Exception x) when (x is ArgumentException or InvalidOperationException or NotSupportedException or SpawnException)
        {
            reason = $"SpawnRefused: {x.Message}";
            return null;
        }
        if (e.IsNone || e.Value < 1024 || e.Value > 0x7fffffff)
        {
            if (!e.IsNone && !e.IsPlayer) Spawn.Destroy(e);
            reason = "SpawnRefused: the body is not a counter-range entity";
            return null;
        }
        try { return Bind(e, request, decor, definer, out reason); }
        catch (Exception)
        {
            // a fault no refusal below names: the creature is in the world already and is no pet's body, so it goes
            Spawn.Destroy(e);
            PetsRuntime.BodyGone(e);
            throw;
        }
    }

    // a creature just spawned becomes a staging body, or is destroyed with the reason
    private PetBody? Bind(EntityId e, PetBodyRequest request, bool decor, ModContext definer, out string? reason)
    {
        reason = null;
        // the players' side, at once (the guard's rows and the broker's lease come with packages 3 and 5)
        Faction? former = null;
        try
        {
            PetsRuntime.As(definer, () =>
            {
                var c = Creatures.Of(e);
                former = c.Faction;
                c.Faction = decor ? Faction.Environment : Faction.PlayerAlly;
                if (request.Creature.Variant is not null) c.Level = request.Level;
                if (Math.Abs(request.Definition.Level.Scale - 1) > 1e-6) c.Scale = (float)request.Definition.Level.Scale;
            });
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            Spawn.Destroy(e);
            reason = $"BodyRefused: its faction could not be set ({x.Message})";
            return null;
        }
        EntityRef body;
        try { body = EntityRef.Of(e); }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException) { body = new EntityRef(e, 0); }
        if (body.IsNone) body = new EntityRef(e, 0);
        var pb = new PetBody(body, WorldEpoch, ++_generations) { Tag = new BodyTag { HealthFraction = request.HealthFraction, Request = request, FormerFaction = former } };
        if (!Attach(pb, request, out reason)) return Abandon(pb, reason);
        _live[pb.Generation] = pb;
        PetsRuntime.BodyMade(e);
        return pb;
    }

    private PetBody? Abandon(PetBody b, string? reason)
    {
        Spawn.Destroy(b.Entity.Id);
        PetsRuntime.BodyGone(b.Entity.Id);
        PetsRuntime.Log(LogLevel.Info, $"Kiln.Pets: a body for pet was refused: {reason}");
        return null;
    }

    public PetBodyPoll Poll(PetBody body, double since, out string? reason)
    {
        reason = null;
        var info = Inspect(body.Entity.Id);
        if (info is null)
        {
            reason = "BodyGone: the new body disappeared";
            return PetBodyPoll.Failed;
        }
        var tag = (BodyTag)body.Tag!;
        var control = ControlPoll(body, out var why);
        if (control == PetBodyPoll.Failed)
        {
            reason = why;
            return PetBodyPoll.Failed;
        }
        // a body with no health at all (peaceful wildlife: no Health component) is ready once its lease is
        if (info.Value.NoHealth && !info.Value.Dead && control == PetBodyPoll.Ready) return PetBodyPoll.Ready;
        if (info.Value.HealthMax > 0 && info.Value.Health > 0 && !info.Value.Dead && control == PetBodyPoll.Ready)
        {
            if (!tag.HealthSet)
            {
                var max = info.Value.HealthMax;
                if (tag.Request.MaxHealth > 0)
                {
                    if (HoldMax(body, tag.Request.MaxHealth, out var refused) is { } held) max = held;
                    // a new entity may not be identifiable in its first steps: a few more, then it comes out with its
                    // creature's number (the record keeps its own)
                    else if (++tag.MaxTries <= 60 && Now - since < 4) return PetBodyPoll.Pending;
                    else PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: pet {tag.Request.Pet}: its own maximum health {tag.Request.MaxHealth} was not set ({refused})");
                }
                // the stored share of its maximum (at least 1): dismiss and relogin never heal a pet
                var hp = Math.Clamp(PetRecord.HealthOf(tag.HealthFraction, max), 1, max);
                if (hp != info.Value.Health) Combat.SetHealth(body.Entity.Id, hp);
                tag.HealthSet = true;
            }
            return PetBodyPoll.Ready;
        }
        if (Now - since >= 5)
        {
            reason = why ?? "BodyNotReady: the body was not ready within 5 s (no player near it?)";
            return PetBodyPoll.Failed;
        }
        return PetBodyPoll.Pending;
    }

    // a pet's own maximum is held by the pets service, not by the mod that asked: it goes with the pet
    private const ulong MaxHealthOwner = 0x4B494C4E_50455453;  // "KILNPETS"

    public bool CanSetMaxHealth(out string? reason)
    {
        reason = Capabilities.Is(CombatCaps.MaxHealth) ? null : $"Unavailable: {Capabilities.Get(CombatCaps.MaxHealth).ReasonText}";
        return reason is null;
    }

    public bool SetMaxHealth(PetBody body, int maximum, double share, out string? reason)
    {
        var info = Inspect(body.Entity.Id);
        if (info is null)
        {
            reason = "BodyGone: the pet's body is gone";
            return false;
        }
        if (info.Value.NoHealth || info.Value.HealthMax <= 0)
        {
            reason = "NoHealth: this body has no health (peaceful wildlife has none)";
            return false;
        }
        if (HoldMax(body, maximum, out reason) is not { } max) return false;
        // the share stays, whatever the game's formula did with the current value
        if (info.Value.Health > 0 && max > 0) Combat.SetHealth(body.Entity.Id, Math.Clamp(PetRecord.HealthOf(share, max), 1, max));
        return true;
    }

    // the body's maximum now held at `maximum` (0: given back); null with why it was not
    private static int? HoldMax(PetBody body, int maximum, out string? reason)
    {
        try
        {
            var r = Combat.SetMaxHealthAs(MaxHealthOwner, body.Entity.Id, maximum, "Pets.SetMaxHealth");
            reason = r.Ok ? null : r.Refusal switch
            {
                MaxHealthRefusal.NoHealth => $"NoHealth: {r.Reason}",
                MaxHealthRefusal.NoIdentity or MaxHealthRefusal.NoWorld => $"BodyNotReady: {r.Reason}",
                _ => $"Unavailable: {r.Reason}",
            };
            return r.Ok ? r.Max : null;
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException)
        {
            reason = $"Unavailable: {x.Message}";
            return null;
        }
    }

    public PetBodyReading Read(PetBody body)
    {
        var info = Inspect(body.Entity.Id);
        if (info is null || body.WorldEpoch != WorldEpoch) return new PetBodyReading(false, 0, 0, false, false, default);
        var (hp, max, dead, pos, none) = info.Value;
        return new PetBodyReading(true, hp, max, dead, NativeDownPending(body), pos, ProtectionLost(body), ControlLost(body), none);
    }

    private static (int Health, int HealthMax, bool Dead, WorldPosition Position, bool NoHealth)? Inspect(EntityId e)
    {
        try
        {
            if (!Spawn.Exists(e)) return null;
            var c = Creatures.Of(e).Inspect();
            World.TryGetPosition(e, out var pos);
            if (c is { HealthMax: > 0 }) return (c.Health, c.HealthMax, c.State == EnemyState.Dead, pos, false);
            // a body with no enemy AI state (wildlife, a farm animal): the engine's own health (kiln.combat), when it has one;
            // the game's peaceful wildlife has no Health component at all (lab r2: a tameable dog)
            if (Combat.TryGetHealth(e, out var h) && h.Max > 0) return (h.Current, h.Max, h.Dead, pos, false);
            return (c?.Health ?? 0, c?.HealthMax ?? 0, c?.State == EnemyState.Dead, pos, !World.Has(e, "Health"));
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    public bool Retire(PetBody body, PetChangeCause cause)
    {
        if (body.WorldEpoch != WorldEpoch)
        {
            _live.Remove(body.Generation);
            return true;  // another world: nothing of it is here to remove (its pet-body mark went with that world; the id may be this world's pet now)
        }
        if (!Detach(body, cause)) return false;   // producers revoked; a rider gets its two steps to get off first
        try
        {
            if (Spawn.Exists(body.Entity.Id)) Spawn.Destroy(body.Entity.Id);
            var gone = !Spawn.Exists(body.Entity.Id);
            if (gone)
            {
                Retired(body);
                _live.Remove(body.Generation);
                PetsRuntime.BodyGone(body.Entity.Id);
            }
            return gone;
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException)
        {
            if (!Tag(body).RetireWarned) PetsRuntime.Log(LogLevel.Warn, $"Kiln.Pets: body {body} could not be retired (logged once): {x.Message}");
            Tag(body).RetireWarned = true;
            return false;
        }
    }

    public bool Activate(PetBody body, out string? reason) => ActivateBody(body, out reason);

    public PetSourceReading? ReadSource(EntityRef creature)
    {
        if (OwnedEntityRuntime.IsOwnedBody(creature.Id)) return null;
        try
        {
            if (creature.IsNone || !Spawn.Exists(creature.Id)) return null;
            if (creature.Id.IsPlayer) return new PetSourceReading(true, true, false, Guid.Empty, 0, 0);
            if (creature.HasSerial && !creature.IsAlive) return null;   // another entity has the id now
            var template = Spawn.Inspect(creature.Id)?.Template ?? Guid.Empty;
            var c = Creatures.Of(creature.Id).Inspect();
            var alive = c is null || (c.State != EnemyState.Dead && (c.HealthMax <= 0 || c.Health > 0));
            return new PetSourceReading(alive, false, PetsRuntime.IsPetBody(creature.Id), template, c?.Health ?? 0, c?.HealthMax ?? 0)
            {
                Variant = CreatureVariants.Of(creature.Id)?.Id,
            };
        }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    public bool RemoveSource(EntityRef creature)
    {
        try { return !creature.IsNone && !creature.Id.IsPlayer && Spawn.Exists(creature.Id) && Spawn.Destroy(creature.Id); }
        catch (Exception x) when (x is NotSupportedException or InvalidOperationException) { return false; }
    }

    public bool Order(PetBody body, PetOrder order, EntityRef target, out string? reason) => SetOrder(body, order, target, out reason);

    // ---- the parts packages 3 (broker) and 5 (native guard) fill ----
    private partial bool Attach(PetBody body, PetBodyRequest request, out string? reason);
    private partial PetBodyPoll ControlPoll(PetBody body, out string? reason);
    private partial string? ControlLost(PetBody body);
    private partial bool ActivateBody(PetBody body, out string? reason);
    private partial bool Detach(PetBody body, PetChangeCause cause);
    private partial void Retired(PetBody body);
    private partial bool SetOrder(PetBody body, PetOrder order, EntityRef target, out string? reason);
    private partial bool NativeDownPending(PetBody body);
    private partial bool ProtectionLost(PetBody body);

    internal static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>IPetStore over Kiln.Saves' service records (scope service/kiln.pets/character/&lt;key&gt;).</summary>
internal sealed class GamePetStore : IPetStore
{
    public bool Available => Lifecycle.IsServerRunning;
    public string? Load(CharacterKey key) => ServiceCharacters.Get(PetsRuntime.ServiceName, key);
    public void Write(CharacterKey key, string json) => ServiceCharacters.Set(PetsRuntime.ServiceName, key, json);
    public void Delete(CharacterKey key) => ServiceCharacters.Remove(PetsRuntime.ServiceName, key);

    public event Action<ServiceCharacters.StagingInfo>? Staging
    {
        add => ServiceCharacters.Staging += value;
        remove => ServiceCharacters.Staging -= value;
    }

    public event Action<ServiceCharacters.Receipt>? Staged
    {
        add => ServiceCharacters.Staged += value;
        remove => ServiceCharacters.Staged -= value;
    }

    public event Action<ServiceCharacters.CommitInfo>? Committed
    {
        add => ServiceCharacters.Committed += value;
        remove => ServiceCharacters.Committed -= value;
    }
}
