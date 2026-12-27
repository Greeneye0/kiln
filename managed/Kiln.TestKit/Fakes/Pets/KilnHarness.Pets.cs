// SPDX-License-Identifier: MIT
// The test kit's Kiln.Pets (API-SHAPE-2 C11): the real roster (definitions, records, bodies, orders, revives, downs, the
// hostile pairs and every event) on a world and a save of the kit's, with owners the test joins. A mod's Pets.Grant,
// Summon, Dismiss, Command, Release, Of and SetHostile run in kiln.Run (or its handlers) as on a server, and each step
// runs the roster's own step. A body is the kit's record of one (no game entity): the test reads them and downs them.
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessPets? _pets;

    /// <summary>The fake of Kiln.Pets' world (created and installed on first use, gone with the harness).</summary>
    public HarnessPets Pets => _pets ??= new HarnessPets(this);

    internal HarnessPets? PetsIfUsed => _pets;

    // the players of the kit's Kiln.Pets and Kiln.Taming. In the game an owner's PlayerRef.Entity is the player's session
    // entity (slot + 1), which the next player in that slot gets after them: a FakePlayer of the character's account in
    // game (Players.Join) gives it, as Players.Find knows it, so state a mod keys by owner.Entity meets the slot's reuse in
    // its tests too. An owner no FakePlayer joined keeps one entity of the kit's own for the harness's life, so both fakes
    // name a character as the same player whichever joined it first, a character that left and joins again is the same
    // player, and no two such characters share an entity
    private readonly Dictionary<CharacterKey, EntityRef> _kitPlayers = [];

    internal PlayerRef KitPlayer(CharacterKey character)
    {
        if (PlayersFake?.Present.FirstOrDefault(p => p.SteamId == character.Account && p.Phase == FakePlayer.Stage.InGame) is { } joined)
            return new PlayerRef(character.Account, character.Id, Call(() => EntityRef.Of(joined.Entity)));
        lock (_kitPlayers)
        {
            if (!_kitPlayers.TryGetValue(character, out var entity))
                _kitPlayers[character] = entity = new EntityRef(new EntityId(0x6000_0001u + (uint)_kitPlayers.Count), 1);
            return new PlayerRef(character.Account, character.Id, entity);
        }
    }
}

/// <summary>Kiln.Pets offline: the owners in game, the pets' bodies and the hostile pairs a mod declared.</summary>
public sealed class HarnessPets
{
    private readonly KilnHarness _kiln;
    private readonly KitPetWorld _world = new();
    private readonly KitPetStore _store = new();

    internal HarnessPets(KilnHarness kiln)
    {
        _kiln = kiln;
        PetsRuntime.TestRows = true;   // every pets.* row on: the kit plays the world, the broker and the guard
        PetCreatures.Source = new KitCreatures();
        kiln.Run(() => { PetsRuntime.UseForTests(_world, _store); });
    }

    /// <summary>A character id for tests: account 0x2222..., id n.</summary>
    public static CharacterKey Character(int n) => new(0x2222333344445555, new Guid(n, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, (byte)n));

    /// <summary>The character is in game at <paramref name="at"/>: the player its requests name (<c>Pets.Summon(player,
    /// ...)</c>). Its records are read when Kiln.Pets first needs them. It is the same player <see cref="HarnessTaming.Join"/>
    /// gives for the character, whichever joined it first, and the same again after a <see cref="Leave"/>. While a
    /// <see cref="FakePlayer"/> of the character's account is in game, the player's entity is that FakePlayer's (slot + 1),
    /// as in the game.</summary>
    public PlayerRef Join(CharacterKey character, WorldPosition at = default, int level = 10)
    {
        if (character.IsNone || character.IsAccountOnly) throw new ArgumentException("a pet owner is a character (account and character id)", nameof(character));
        return _world.Join(_kiln.KitPlayer(character), at, level);
    }

    /// <summary>The character left: its pets' bodies are retired at the next step (records and wishes kept).</summary>
    public void Leave(CharacterKey character) => _world.Leave(character);

    /// <summary>The character's pets, as <c>Pets.Of</c> answers on the tick thread.</summary>
    public IReadOnlyList<PetSnapshot> Of(CharacterKey character) => _kiln.Run(() => Kiln.Pets.Of(character));

    /// <summary>The pets' live bodies (the kit's entities: no game entity stands behind them).</summary>
    public IReadOnlyList<EntityRef> Bodies => _world.LiveBodies();

    /// <summary>The pet's body takes a lethal hit: the roster sees it at the next step and the pet goes down as its
    /// definition says.</summary>
    /// <exception cref="ArgumentException">The pet has no live body.</exception>
    public void Down(PetId pet) => _world.Down(pet);

    /// <summary>No player is near the pet's body (false: one is again), as when its owner is far off. An order that has to
    /// change how the pet is held waits then, and a Follow or an Attack does nothing: <see cref="PetSnapshot.OrderState"/> is
    /// <see cref="PetOrderState.WaitingForBody"/> (a pet that stays is carried out), and
    /// <see cref="PetOrderStateChangedEvent"/> is posted at the next step. The kit has no
    /// <see cref="PetOrderState.Starting"/>: its orders are under way at once. Since 0.2.0-dev.33.28.</summary>
    /// <exception cref="ArgumentException">The pet has no live body.</exception>
    public void SetAsleep(PetId pet, bool asleep = true) => _world.SetAsleep(pet, asleep);

    /// <summary>A rider takes the pet's body (false: gets off): <see cref="PetOrderState.WaitingUnderRide"/> meanwhile, and
    /// the order comes after. The change is posted at the next step. Since 0.2.0-dev.33.28.</summary>
    /// <exception cref="ArgumentException">The pet has no live body.</exception>
    public void SetRidden(PetId pet, bool ridden = true) => _world.SetRidden(pet, ridden);

    /// <summary>The character pairs a mod declared hostile (<c>Pets.SetHostile</c>), each pair once.</summary>
    public IReadOnlyList<(CharacterKey A, CharacterKey B)> HostilePairs =>
        _kiln.Run(() => PetsRuntime.Roster?.HostilePairs ?? []);

    internal void End()
    {
        PetsRuntime.StopForTests();
        PetsRuntime.TestRows = false;
        PetCreatures.ResetForTests();
    }
}

/// <summary>Every <c>game:</c> creature id is a walking enemy of the kit (a template of its own, levels 1..255); creature
/// blocks resolve as Kiln.Pets registers them.</summary>
internal sealed class KitCreatures : IPetCreatureSource
{
    public bool Ready => true;

    public PetCreatureInfo? Resolve(string id, out string? reason)
    {
        reason = null;
        var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id));
        return new PetCreatureInfo(id, new Guid(h.AsSpan(0, 16)), null, PetDefinitionRules.MaxLevel, id[(id.IndexOf(':') + 1)..]);
    }
}

/// <summary>The kit's world for the roster: owners the test joined, bodies kept here, ground everywhere.</summary>
internal sealed class KitPetWorld : IPetWorld
{
    private static readonly GamePetWorld Clock = new();
    private readonly Dictionary<CharacterKey, PetOwner> _online = [];
    private readonly Dictionary<uint, (PetBodyRequest Request, int Health, int Max, bool Down)> _bodies = [];
    private uint _next = 0x7000_0000;
    private ulong _sessions, _generations;

    public ulong WorldEpoch => 1;
    public ulong Step => ServiceTick.Step;
    public double Now => Clock.Now;

    public PlayerRef Join(PlayerRef who, WorldPosition at, int level)
    {
        var key = new CharacterKey(who.SteamId, who.CharacterId);
        _online[key] = new PetOwner(key, who.Entity, at, level, ++_sessions);
        return who;
    }

    public void Leave(CharacterKey key) => _online.Remove(key);

    public IReadOnlyList<EntityRef> LiveBodies() => _bodies.Keys.Select(e => new EntityRef(new EntityId(e), 1)).ToList();

    public void Down(PetId pet)
    {
        var e = BodyOf(pet);
        _bodies[e] = _bodies[e] with { Health = 0, Down = true };
    }

    private uint BodyOf(PetId pet)
    {
        var e = _bodies.FirstOrDefault(b => b.Value.Request.Pet == pet).Key;
        return e != 0 ? e : throw new ArgumentException($"pet {pet} has no live body", nameof(pet));
    }

    // what holds each body, as the game's leases do: the order in force, one that waits for somebody near, and who is near
    private readonly Dictionary<uint, PetOrder> _held = [], _wanted = [];
    private readonly HashSet<uint> _asleep = [], _ridden = [];

    public void SetAsleep(PetId pet, bool asleep)
    {
        var e = BodyOf(pet);
        if (asleep) _asleep.Add(e);
        else
        {
            _asleep.Remove(e);
            if (_wanted.Remove(e, out var order)) _held[e] = order;
        }
    }

    public void SetRidden(PetId pet, bool ridden)
    {
        var e = BodyOf(pet);
        if (!ridden) _ridden.Remove(e);
        else
        {
            SetAsleep(pet, false);   // a rider is somebody near
            _ridden.Add(e);
        }
    }

    public PetOrderState OrderState(PetBody body)
    {
        var e = body.Entity.Id.Value;
        if (_ridden.Contains(e)) return PetOrderState.WaitingUnderRide;
        return _asleep.Contains(e) && (_wanted.ContainsKey(e) || _held.GetValueOrDefault(e) != PetOrder.Stay)
            ? PetOrderState.WaitingForBody : PetOrderState.CarriedOut;
    }

    public bool CanMakeBodies(out string reason)
    {
        reason = "";
        return true;
    }

    public PetOwner? Owner(PlayerRef who, out string? reason)
    {
        reason = null;
        foreach (var o in _online.Values)
            if (!who.Entity.IsNone ? o.Entity.Id == who.Entity.Id : who.CharacterId != Guid.Empty && o.Key.Id == who.CharacterId) return o;
        reason = who.IsNone ? "NoOwner: no player" : "OwnerOffline: the owner is not in game";
        return null;
    }

    public PetOwner? OnlineOwner(CharacterKey key) => _online.TryGetValue(key, out var o) ? o : null;
    public IReadOnlyList<PetOwner> OnlineOwners() => _online.Values.ToList();

    public WorldPosition? SafeGround(WorldPosition near, double minRadius, double maxRadius, PetDefinition definition, PetCreatureInfo? creature, EntityId owner, PlacementSearch? search = null) =>
        new WorldPosition(near.X + (float)Math.Max(minRadius, 1), near.Y, near.Z);

    public PetBody? CreateBody(PetBodyRequest request, out string? reason)
    {
        reason = null;
        var e = _next++;
        var max = request.MaxHealth > 0 ? request.MaxHealth : 100;
        _bodies[e] = (request, max, max, false);
        return new PetBody(new EntityRef(new EntityId(e), 1), WorldEpoch, ++_generations);
    }

    public PetBodyPoll Poll(PetBody body, double since, out string? reason)
    {
        reason = _bodies.ContainsKey(body.Entity.Id.Value) ? null : "BodyGone";
        return reason is null ? PetBodyPoll.Ready : PetBodyPoll.Failed;
    }

    public bool Activate(PetBody body, out string? reason)
    {
        reason = null;
        return true;
    }

    public PetBodyReading Read(PetBody body) =>
        _bodies.TryGetValue(body.Entity.Id.Value, out var b)
            ? new PetBodyReading(true, b.Health, b.Max, false, b.Down, b.Request.Position)
            : new PetBodyReading(false, 0, 0, false, false, default);

    public bool CanSetMaxHealth(out string? reason)
    {
        reason = null;
        return true;
    }

    public bool SetMaxHealth(PetBody body, int maximum, double share, out string? reason)
    {
        reason = null;
        var e = body.Entity.Id.Value;
        var max = maximum > 0 ? maximum : 100;   // the kit's creatures have 100
        _bodies[e] = _bodies[e] with { Max = max, Health = Math.Clamp(PetRecord.HealthOf(share, max), 1, max) };
        return true;
    }

    public int? OwnerHealth(PetOwner owner) => 100;
    public PetTargetInfo Classify(EntityRef target) => default;
    public void SyncHostility(IReadOnlyCollection<(CharacterKey A, CharacterKey B)> pairs) { }

    public bool Order(PetBody body, PetOrder order, EntityRef target, out string? reason)
    {
        reason = null;
        var e = body.Entity.Id.Value;
        if (_asleep.Contains(e) && order != _held.GetValueOrDefault(e)) _wanted[e] = order;
        else
        {
            _wanted.Remove(e);
            _held[e] = order;
        }
        return true;
    }

    public bool Retire(PetBody body, PetChangeCause cause)
    {
        var e = body.Entity.Id.Value;
        _bodies.Remove(e);
        _decors.Remove(e);
        _held.Remove(e);
        _wanted.Remove(e);
        _asleep.Remove(e);
        _ridden.Remove(e);
        return true;
    }

    // a downed pet's decorative body (PetDownedOutcome.Body): kept apart from the live bodies the test reads
    private readonly HashSet<uint> _decors = [];

    public PetBody? CreateDecor(PetBodyRequest request, out string? reason)
    {
        reason = null;
        var e = _next++;
        _decors.Add(e);
        return new PetBody(new EntityRef(new EntityId(e), 1), WorldEpoch, ++_generations);
    }

    public bool HoldDecor(PetBody decor) => _decors.Contains(decor.Entity.Id.Value);

    // the kit's world has no creatures of its own to adopt: Pets.Adopt answers SourceGone, and nothing is removed
    public PetSourceReading? ReadSource(EntityRef creature) => null;
    public bool RemoveSource(EntityRef creature) => false;

    // nor one to take as a body: Pets.SummonInto answers SourceGone; a pet set free loses its body here
    public PetHeld? HoldCreature(EntityRef creature, PetId pet, out string? reason)
    {
        reason = "SourceGone: the creature is not there";
        return null;
    }

    public PetBodyPoll PollHeld(PetHeld held, double since, out string? reason)
    {
        reason = "SourceGone: the creature is not there";
        return PetBodyPoll.Failed;
    }

    public void FreeCreature(PetHeld held) { }

    public PetBody? TakeBody(PetHeld held, PetBodyRequest request, out string? reason)
    {
        reason = "SourceGone: the creature is not there";
        return null;
    }

    public bool TurnLoose(PetBody body, out string? reason)
    {
        reason = null;
        return Retire(body, PetChangeCause.Request);
    }
}

/// <summary>The kit's save for the roster: records in memory, no staging (a test of save receipts uses Kiln.Pets.Tests').</summary>
internal sealed class KitPetStore : IPetStore
{
    private readonly Dictionary<CharacterKey, string> _docs = [];
    public bool Available => true;
    public string? Load(CharacterKey key) => _docs.GetValueOrDefault(key);
    public void Write(CharacterKey key, string json) => _docs[key] = json;
    public void Delete(CharacterKey key) => _docs.Remove(key);
#pragma warning disable CS0067 // the kit never stages a save
    public event Action<ServiceCharacters.StagingInfo>? Staging;
    public event Action<ServiceCharacters.Receipt>? Staged;
    public event Action<ServiceCharacters.CommitInfo>? Committed;
#pragma warning restore CS0067
}
