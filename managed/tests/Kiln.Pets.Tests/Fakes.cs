// SPDX-License-Identifier: MIT
// A deterministic world and save for the roster: owners stand where the test puts them, bodies are made at once and are
// ready after a set number of steps, health is what the test writes, the save stages and commits when the test says.
using Kiln;

namespace Kiln.PetsTests;

internal sealed class FakeWorld : IPetWorld
{
    public ulong WorldEpoch { get; set; } = 1;
    public ulong Step { get; set; } = 1;
    public double Now { get; set; }
    public bool BodiesOn { get; set; } = true;
    public bool GroundOn { get; set; } = true;
    public int ReadySteps { get; set; } = 1;
    public bool RetireRefuses { get; set; }
    public string? OrderRefusal { get; set; }
    public readonly List<(uint Body, PetOrder Order)> Orders = [];
    public string? CreateRefusal { get; set; }
    /// <summary>The entity of a new body (FarOrderTests: one of the kit's, so the broker's fake can lease it).</summary>
    public Func<WorldPosition, uint>? NewEntity;
    public readonly Dictionary<CharacterKey, PetOwner> Online = [];
    public readonly Dictionary<uint, FakeBody> Bodies = [];
    public readonly List<string> Log = [];
    /// <summary>The calls that throw while they are named here, every time (a fault no request caused): create, poll,
    /// activate, read, retire, order, hostility, health, ground, source, decor, hold, take, loose. <see cref="FakeBody.Faulty"/>:
    /// the same for one body.</summary>
    public readonly HashSet<string> Faulty = [];
    public readonly Dictionary<string, int> Faults = [];
    public readonly List<FakeBody> Made = [];   // every body there ever was, also those gone
    private void At(string call, PetBody? of = null)
    {
        if (!Faulty.Contains(call) && !(of?.Tag is FakeBody { Faulty: { } own } && own.Contains(call))) return;
        Faults[call] = Faults.GetValueOrDefault(call) + 1;
        throw new NullReferenceException($"{call}, in the test");
    }
    private uint _next = 2000;
    private ulong _sessions = 100;
    private ulong _gen;

    internal sealed class FakeBody
    {
        public uint Entity;
        public int Health = 100, Max = 100, Natural = 100;
        public bool Dead, DownPending, ProtectionLost, NoHealth;
        public string? ControlLost;
        public PetOrderState Doing = PetOrderState.CarriedOut;
        public WorldPosition Position;
        public int ReadyIn;
        public bool Active;
        public PetBodyRequest Request = null!;
        public HashSet<string>? Faulty;   // calls about this body that throw
        public bool RetireRefuses;        // the game does not let go of this one
        public int Riders;                // retirements that only put the rider down first, as the game's do
    }

    public PetOwner Join(CharacterKey key, WorldPosition at = default, int level = 10)
    {
        var o = new PetOwner(key, new EntityRef(new EntityId((uint)(Online.Count + 1)), 1), at, level, ++_sessions);
        Online[key] = o;
        return o;
    }

    public void Leave(CharacterKey key) => Online.Remove(key);

    public void Move(CharacterKey key, WorldPosition to) => Online[key] = Online[key] with { Position = to };

    public bool CanMakeBodies(out string reason)
    {
        reason = BodiesOn ? "" : "SpawnUnavailable: off in the test";
        return BodiesOn;
    }

    public PetOwner? Owner(PlayerRef who, out string? reason)
    {
        reason = null;
        foreach (var o in Online.Values)
            if (o.Entity.Id == who.Entity.Id) return o.Key == OwnerFault ? throw new NullReferenceException("in the test") : o;
        reason = "OwnerOffline: the owner is not in game";
        return null;
    }

    public int OnlineOwnersCalls;
    /// <summary>The owner whose lookup throws (a fault no request caused).</summary>
    public CharacterKey? OwnerFault { get; set; }
    public PetOwner? OnlineOwner(CharacterKey key) =>
        key == OwnerFault ? throw new NullReferenceException("in the test") : Online.TryGetValue(key, out var o) ? o : null;
    public IReadOnlyList<PetOwner> OnlineOwners() { OnlineOwnersCalls++; return Online.Values.ToList(); }

    /// <summary>A decorative body's parts, as the game makes them with a creature (lab: a wolf's hookshot and weak-spot
    /// entities, within the placement's keep-away of every spot near it): while one lies, and for this long after it went,
    /// no spot near it is free, whatever entity the placement leaves out. Negative: no parts.</summary>
    public double DecorPartsSeconds { get; set; } = -1;
    private double _partsUntil = double.NegativeInfinity;

    /// <summary>The next looks that run out of the step's ground queries.</summary>
    public int NotLooked;
    /// <summary>The next looks whose land is not loaded yet, or while <see cref="LandNotLoaded"/> / <see cref="IsUnloaded"/> holds.</summary>
    public int NotLoaded;
    public bool LandNotLoaded;
    public Func<WorldPosition, bool>? IsUnloaded;
    public int Looks;

    public WorldPosition? SafeGround(WorldPosition near, double minRadius, double maxRadius, PetDefinition definition, PetCreatureInfo? creature, EntityId owner,
        PlacementSearch? search = null)
    {
        At("ground");
        Looks++;
        if (search is not null)
        {
            search.NotLooked = NotLooked > 0;
            search.NotLoaded = false;
        }
        if (NotLooked > 0)
        {
            NotLooked--;
            return null;
        }
        if (LandNotLoaded || NotLoaded > 0 || IsUnloaded?.Invoke(near) == true)
        {
            if (NotLoaded > 0) NotLoaded--;
            if (search is not null) search.NotLoaded = true;
            return null;
        }
        if (DecorPartsSeconds >= 0 && (Decors.Any(Bodies.ContainsKey) || Now < _partsUntil)) return null;
        return GroundOn ? new WorldPosition(near.X + Math.Max(minRadius, 1), near.Y, near.Z) : null;
    }

    public PetBody? CreateBody(PetBodyRequest request, out string? reason)
    {
        At("create");
        reason = CreateRefusal;
        if (reason is not null) return null;
        var b = new FakeBody { Entity = NewEntity?.Invoke(request.Position) ?? _next++, Position = request.Position, ReadyIn = ReadySteps, Request = request };
        if (request.MaxHealth > 0) b.Max = request.MaxHealth;
        b.Health = Math.Clamp(PetRecord.HealthOf(request.HealthFraction, b.Max), 1, b.Max);
        Bodies[b.Entity] = b;
        Made.Add(b);
        Log.Add($"create {b.Entity} for {request.Pet}");
        return new PetBody(new EntityRef(new EntityId(b.Entity), 7), WorldEpoch, ++_gen) { Tag = b };
    }

    public PetBodyPoll Poll(PetBody body, double since, out string? reason)
    {
        At("poll", body);
        reason = null;
        if (!Bodies.TryGetValue(body.Entity.Id.Value, out var b))
        {
            reason = "BodyGone";
            return PetBodyPoll.Failed;
        }
        if (b.ReadyIn-- > 0)
        {
            if (Now - since >= 5)
            {
                reason = "BodyNotReady: not ready within 5 s";
                return PetBodyPoll.Failed;
            }
            return PetBodyPoll.Pending;
        }
        return PetBodyPoll.Ready;
    }

    /// <summary>The next activations that throw.</summary>
    public int ActivateFaults { get; set; }

    public PetOrderState OrderState(PetBody body) => Bodies.TryGetValue(body.Entity.Id.Value, out var b) ? b.Doing : PetOrderState.None;

    public bool Activate(PetBody body, out string? reason)
    {
        At("activate", body);
        reason = null;
        if (ActivateFaults > 0 && ActivateFaults-- > 0) throw new NullReferenceException("in the test");
        Bodies[body.Entity.Id.Value].Active = true;
        return true;
    }

    public PetBodyReading Read(PetBody body)
    {
        At("read", body);
        return Bodies.TryGetValue(body.Entity.Id.Value, out var b) && body.WorldEpoch == WorldEpoch
            ? new PetBodyReading(true, b.Health, b.Max, b.Dead, b.DownPending, b.Position, b.ProtectionLost, b.ControlLost, b.NoHealth)
            : new PetBodyReading(false, 0, 0, false, false, default);
    }

    /// <summary>Why no body's maximum can be set here; why this body's was refused.</summary>
    public string? CannotSetMax, MaxRefusal;

    public bool CanSetMaxHealth(out string? reason)
    {
        reason = CannotSetMax;
        return reason is null;
    }

    public bool SetMaxHealth(PetBody body, int maximum, double share, out string? reason)
    {
        At("max", body);
        reason = MaxRefusal;
        if (reason is not null) return false;
        var b = Bodies[body.Entity.Id.Value];
        b.Max = maximum > 0 ? maximum : b.Natural;
        b.Health = Math.Clamp(PetRecord.HealthOf(share, b.Max), 1, b.Max);
        return true;
    }

    public readonly Dictionary<CharacterKey, int> OwnerHp = [];
    public int? OwnerHealth(PetOwner owner)
    {
        At("health");
        return OwnerHp.TryGetValue(owner.Key, out var h) ? h : 100;
    }
    public readonly Dictionary<uint, PetTargetInfo> Targets = [];
    public readonly List<List<(CharacterKey A, CharacterKey B)>> HostilitySyncs = [];
    public PetTargetInfo Classify(EntityRef target) => Targets.TryGetValue(target.Id.Value, out var t) ? t : default;
    public void SyncHostility(IReadOnlyCollection<(CharacterKey A, CharacterKey B)> pairs)
    {
        At("hostility");
        HostilitySyncs.Add(pairs.ToList());
    }

    public bool Order(PetBody body, PetOrder order, EntityRef target, out string? reason)
    {
        At("order", body);
        reason = OrderRefusal;
        if (reason is not null) return false;
        Orders.Add((body.Entity.Id.Value, order));
        return true;
    }

    public string? DecorRefusal { get; set; }
    public readonly List<uint> Decors = [];
    public int Holds;

    public PetBody? CreateDecor(PetBodyRequest request, out string? reason)
    {
        At("decor");
        reason = DecorRefusal;
        if (reason is not null) return null;
        var b = new FakeBody { Entity = _next++, Position = request.Position, Request = request };
        Bodies[b.Entity] = b;
        Made.Add(b);
        Decors.Add(b.Entity);
        Log.Add($"decor {b.Entity} for {request.Pet}");
        return new PetBody(new EntityRef(new EntityId(b.Entity), 7), WorldEpoch, ++_gen) { Tag = b };
    }

    public bool HoldDecor(PetBody decor)
    {
        At("hold", decor);
        if (!Bodies.ContainsKey(decor.Entity.Id.Value)) return false;
        Holds++;
        return true;
    }

    public readonly Dictionary<uint, PetSourceReading> Sources = [];
    public readonly List<uint> Removed = [];
    public bool RemoveRefuses { get; set; }
    public PetSourceReading? ReadSource(EntityRef creature) => Sources.TryGetValue(creature.Id.Value, out var s) ? s : null;

    public bool RemoveSource(EntityRef creature)
    {
        At("source");
        if (RemoveRefuses || !Sources.Remove(creature.Id.Value)) return false;
        Removed.Add(creature.Id.Value);
        return true;
    }

    // ---- a creature of the world as a body (its Sources entry says what it is) ----

    public string? HoldRefusal, TakeRefusal, HeldLost, LooseRefusal;
    public int HoldSteps = 1;                                  // steps before the broker has a held creature
    public readonly Dictionary<uint, int> Held = [];
    public readonly List<uint> Freed = [], Taken = [], Loose = [];

    public PetHeld? HoldCreature(EntityRef creature, PetId pet, out string? reason)
    {
        At("take");
        var id = creature.Id.Value;
        reason = HoldRefusal ?? (Held.ContainsKey(id) ? "Busy: the creature is being taken already"
            : Sources.ContainsKey(id) ? null : "SourceGone: the creature is not there");
        if (reason is not null) return null;
        Held[id] = HoldSteps;
        return new PetHeld(creature, WorldEpoch);
    }

    public PetBodyPoll PollHeld(PetHeld held, double since, out string? reason)
    {
        var id = held.Creature.Id.Value;
        reason = !Sources.ContainsKey(id) ? "SourceGone: the creature is not there" : HeldLost;
        if (reason is not null) return PetBodyPoll.Failed;
        if (Held[id] <= 0) return PetBodyPoll.Ready;
        Held[id]--;
        if (Now - since < 5) return PetBodyPoll.Pending;
        reason = "BodyNotReady: the creature was not ready within 5 s";
        return PetBodyPoll.Failed;
    }

    public void FreeCreature(PetHeld held)
    {
        if (Held.Remove(held.Creature.Id.Value)) Freed.Add(held.Creature.Id.Value);
    }

    public PetBody? TakeBody(PetHeld held, PetBodyRequest request, out string? reason)
    {
        At("take");
        var id = held.Creature.Id.Value;
        reason = TakeRefusal;
        if (reason is not null)
        {
            FreeCreature(held);
            return null;
        }
        Held.Remove(id);
        var src = Sources[id];
        Sources[id] = src with { IsPet = true };
        var max = request.MaxHealth > 0 ? request.MaxHealth : src.HealthMax > 0 ? src.HealthMax : 100;
        var b = new FakeBody
        {
            Entity = id, Position = request.Position, ReadyIn = ReadySteps, Request = request, Max = max,
            Natural = src.HealthMax > 0 ? src.HealthMax : 100,
        };
        b.Health = Math.Clamp(PetRecord.HealthOf(request.HealthFraction, max), 1, max);
        Bodies[id] = b;
        Made.Add(b);
        Taken.Add(id);
        Log.Add($"take {id} for {request.Pet}");
        return new PetBody(held.Creature, WorldEpoch, ++_gen) { Tag = b, Taken = true };
    }

    public bool TurnLoose(PetBody body, out string? reason)
    {
        At("loose", body);
        var id = body.Entity.Id.Value;
        if (!Bodies.TryGetValue(id, out var b)) reason = "BodyGone: the pet's body is gone";
        else if (b.Riders > 0) reason = "ControlRefused: somebody rides it";
        else if (b.DownPending) reason = "BodyDowned: it is going down";
        else reason = LooseRefusal;
        if (reason is not null) return false;
        Bodies.Remove(id);
        Loose.Add(id);
        var was = Sources.TryGetValue(id, out var s) ? s : new PetSourceReading(true, false, false, default, 0, 0);
        Sources[id] = was with { IsPet = false, Health = b!.Health, HealthMax = b.Natural };
        Log.Add($"loose {id}");
        return true;
    }

    public bool Retire(PetBody body, PetChangeCause cause)
    {
        At("retire", body);
        if (RetireRefuses || (body.Tag is FakeBody { RetireRefuses: true } && Bodies.ContainsKey(body.Entity.Id.Value))) return false;
        if (body.Tag is FakeBody { Riders: > 0 } ridden && body.WorldEpoch == WorldEpoch)
        {
            ridden.Riders--;
            return false;
        }
        if (DecorPartsSeconds >= 0 && Decors.Contains(body.Entity.Id.Value) && Bodies.ContainsKey(body.Entity.Id.Value)) _partsUntil = Now + DecorPartsSeconds;
        Bodies.Remove(body.Entity.Id.Value);
        Log.Add($"retire {body.Entity.Id.Value} {cause}");
        return true;
    }
}

internal sealed class FakeStore : IPetStore
{
    public bool Available { get; set; } = true;
    public readonly Dictionary<CharacterKey, string> Docs = [];
    public int Session = 1;
    public event Action<ServiceCharacters.StagingInfo>? Staging;
    public event Action<ServiceCharacters.Receipt>? Staged;
    public event Action<ServiceCharacters.CommitInfo>? Committed;

    public string? Load(CharacterKey key) => Docs.GetValueOrDefault(key);
    public void Write(CharacterKey key, string json) => Docs[key] = json;
    public void Delete(CharacterKey key) => Docs.Remove(key);

    /// <summary>One staging as Kiln.Saves does it: participants write, then each document is serialized as its bundle.</summary>
    public void Stage(uint gen, bool snapshot)
    {
        Staging?.Invoke(new ServiceCharacters.StagingInfo(gen, snapshot, false, Session));
        foreach (var (key, json) in Docs)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{{\"format\":1,\"scope\":\"service/kiln.pets/character/{key.Text}\",\"keys\":{{\"record\":{json}}}}}");
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            Staged?.Invoke(new ServiceCharacters.Receipt("kiln.pets", key, gen, snapshot, Session, sha, bytes));
        }
    }

    public void Commit(uint gen) => Committed?.Invoke(new ServiceCharacters.CommitInfo(gen, 1000 + gen, Session));
}
