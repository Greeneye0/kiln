// SPDX-License-Identifier: MIT
// What Kiln.Pets' roster asks of the engine and of the save (internal). GamePetWorld and GamePetStore answer in a game; the
// tests have fakes with a deterministic clock. The roster never touches a game service itself.
namespace Kiln;

/// <summary>An owner in the world: the character, its session entity and where it stands.</summary>
internal readonly record struct PetOwner(CharacterKey Key, EntityRef Entity, WorldPosition Position, int Level, ulong Session);

/// <summary>What the roster asks for when it makes a body.</summary>
internal sealed record PetBodyRequest
{
    public required PetId Pet { get; init; }
    public required CharacterKey Owner { get; init; }
    public required ulong OwnerSession { get; init; }
    public required PetDefinition Definition { get; init; }
    public required PetCreatureInfo Creature { get; init; }
    /// <summary>A taken creature that is one the definition also takes (<see cref="PetDefinition.AlsoTakes"/>): it stays as it
    /// is, with no variant and no scale of the definition's.</summary>
    public bool AsItIs { get; init; }
    public required WorldPosition Position { get; init; }
    public required int Level { get; init; }
    public required double HealthFraction { get; init; }
    /// <summary>The pet's own maximum health (<see cref="Pets.SetMaxHealth"/>); 0: its creature's.</summary>
    public int MaxHealth { get; init; }
    /// <summary>A revive's body: an inert preview until its cost is paid (19d §4.5); a summon's body activates when ready.</summary>
    public bool Preview { get; init; }
}

/// <summary>A creature of the world under Kiln's hold, on its way to being a pet's body.</summary>
internal sealed class PetHeld(EntityRef creature, ulong worldEpoch)
{
    public EntityRef Creature { get; } = creature;
    public ulong WorldEpoch { get; } = worldEpoch;
    /// <summary>The world's own state for it.</summary>
    public object? Tag { get; set; }
}

/// <summary>A body the world made for a pet (a staging body until <see cref="IPetWorld.Activate"/>).</summary>
internal sealed class PetBody(EntityRef entity, ulong worldEpoch, ulong generation)
{
    /// <summary>It is a creature of the world that was taken over, not one the world made: it is let go, never destroyed,
    /// while it is not a pet's live body yet.</summary>
    public bool Taken { get; init; }
    /// <summary>What a taken body really is; null for a body the world made (the definition's creature).</summary>
    public PetCreatureInfo? Creature { get; set; }
    public EntityRef Entity { get; } = entity;
    public ulong WorldEpoch { get; } = worldEpoch;
    public ulong Generation { get; } = generation;
    /// <summary>The world's own state for it (leases, native rows).</summary>
    public object? Tag { get; set; }
    public override string ToString() => $"{Entity}/g{Generation}";
}

/// <summary>A body's state as the world reads it at the start of a step.</summary>
/// <param name="Exists">The entity is there.</param>
/// <param name="Health">Its health (signed; 0 or less: lethal).</param>
/// <param name="HealthMax">Its maximum.</param>
/// <param name="Dead">The engine's dead or death-pending flag is set.</param>
/// <param name="DownPending">The native guard latched a down (pkg 5).</param>
/// <param name="Position">Where it is.</param>
/// <param name="ProtectionLost">Kiln can no longer protect it (its rows or a capability went away).</param>
/// <param name="ControlLost">A lease of the pet's ended without its asking (the broker failed it): why; null otherwise.</param>
/// <param name="NoHealth">The body has no health at all (the game's peaceful wildlife has no Health component): it cannot be
/// hurt to a down; only a lost body, the engine's dead flag or a latched down count.</param>
internal readonly record struct PetBodyReading(bool Exists, int Health, int HealthMax, bool Dead, bool DownPending, WorldPosition Position, bool ProtectionLost = false,
    string? ControlLost = null, bool NoHealth = false)
{
    public bool Lethal => Exists && (Dead || DownPending || (!NoHealth && Health <= 0));
}

internal enum PetBodyPoll { Pending, Ready, Failed }

/// <summary>What the world says of a would-be target (the roster adds what it knows of pets).</summary>
internal readonly record struct PetTargetInfo(bool Exists, bool Alive, bool IsPlayer, CharacterKey Player, Faction Faction, bool EnemyAi);

internal interface IPetWorld
{
    /// <summary>The server world's session number (0: no server world here).</summary>
    ulong WorldEpoch { get; }
    /// <summary>The server step.</summary>
    ulong Step { get; }
    /// <summary>Simulation seconds: the game's world clock in a game (never the step count), the test's in tests.</summary>
    double Now { get; }
    /// <summary>Bodies can be made and retired here (pets.summon); else why not.</summary>
    bool CanMakeBodies(out string reason);
    /// <summary>An owner in game, or null with the reason (offline, no character, account-only key).</summary>
    PetOwner? Owner(PlayerRef who, out string? reason);
    /// <summary>The character's owner in game, or null.</summary>
    PetOwner? OnlineOwner(CharacterKey key);
    /// <summary>Every character in game.</summary>
    IReadOnlyList<PetOwner> OnlineOwners();
    /// <summary>A safe spot on the ground within <paramref name="minRadius"/>..<paramref name="maxRadius"/> of
    /// <paramref name="near"/> for a body of <paramref name="definition"/>; null when none. <paramref name="owner"/> (the
    /// owner's player entity, standing at or next to <paramref name="near"/>) never counts as an entity in the way.</summary>
    WorldPosition? SafeGround(WorldPosition near, double minRadius, double maxRadius, PetDefinition definition, PetCreatureInfo? creature, EntityId owner, PlacementSearch? search = null);
    /// <summary>Makes a protected staging body now (synchronously, on the tick), or null with the reason.</summary>
    PetBody? CreateBody(PetBodyRequest request, out string? reason);
    /// <summary>Whether a staging body is ready (health initialized, placed, quiet); Failed after its bound with the reason.</summary>
    PetBodyPoll Poll(PetBody body, double since, out string? reason);
    /// <summary>A ready staging body becomes the pet's live body (its native row activated, its base lease taken).</summary>
    bool Activate(PetBody body, out string? reason);
    /// <summary>Holds a creature of the world that may become a pet's body: the broker's preparation lease (its AI stands
    /// still). Null with the reason: nothing changed.</summary>
    PetHeld? HoldCreature(EntityRef creature, PetId pet, out string? reason);
    /// <summary>Whether the held creature can be taken yet; Failed after its bound with the reason.</summary>
    PetBodyPoll PollHeld(PetHeld held, double since, out string? reason);
    /// <summary>Lets a held creature go as it was.</summary>
    void FreeCreature(PetHeld held);
    /// <summary>The held creature becomes a staging body, as <see cref="CreateBody"/>'s is. Null with the reason: the
    /// creature is free again, as it was.</summary>
    PetBody? TakeBody(PetHeld held, PetBodyRequest request, out string? reason);
    /// <summary>A body stops being a pet's and lives on as a creature: unguarded, on its own side and AI again. False with
    /// the reason: it stays as it was.</summary>
    bool TurnLoose(PetBody body, out string? reason);
    /// <summary>The body now.</summary>
    PetBodyReading Read(PetBody body);
    /// <summary>Whether a body's maximum can be set here at all.</summary>
    bool CanSetMaxHealth(out string? reason);
    /// <summary>Gives a live body the maximum <paramref name="maximum"/> (0: its own again) and puts its health at
    /// <paramref name="share"/> of it.</summary>
    bool SetMaxHealth(PetBody body, int maximum, double share, out string? reason);
    /// <summary>The owner's health now (null: unknown): a revive channel watches it.</summary>
    int? OwnerHealth(PetOwner owner);
    /// <summary>A would-be attack target, as the game has it now.</summary>
    PetTargetInfo Classify(EntityRef target);
    /// <summary>The declared hostile character pairs (PvP by mod rule): the native rule gets the pairs of characters in game.</summary>
    void SyncHostility(IReadOnlyCollection<(CharacterKey A, CharacterKey B)> pairs);
    /// <summary>A live body's order: its base lease (Follow, Stay) or a PetCombat lease (Attack). Admission only.</summary>
    bool Order(PetBody body, PetOrder order, EntityRef target, out string? reason);
    /// <summary>What a live body's order is doing now, from its leases as the last read or order found them.</summary>
    PetOrderState OrderState(PetBody body);
    /// <summary>Removes the body (its producers revoked first) and confirms it is gone; false when it is still there.</summary>
    bool Retire(PetBody body, PetChangeCause cause);
    /// <summary>A downed pet's decorative body (PetDownedOutcome.Body): an inert body of the pet's creature at
    /// <c>request.Position</c>, on no side, invulnerable and harmless, held still; null with the reason when none could be
    /// made. Retired with <see cref="Retire"/>.</summary>
    PetBody? CreateDecor(PetBodyRequest request, out string? reason);
    /// <summary>Each step while it lies: it is held still in the Dead animation state (while the broker lets it); false when
    /// it is gone.</summary>
    bool HoldDecor(PetBody decor);
    /// <summary>A creature a pet record is made over (Pets.Adopt), as the game has it now; null when it is not there.</summary>
    PetSourceReading? ReadSource(EntityRef creature);
    /// <summary>Removes an adopted creature's own body once its record is made (kiln.spawn); false when it could not.</summary>
    bool RemoveSource(EntityRef creature);
}

/// <summary>A creature to adopt (Pets.Adopt): what it is and how it is now.</summary>
/// <param name="Alive">It exists and is not dead.</param>
/// <param name="IsPlayer">It is a player.</param>
/// <param name="IsPet">It is a pet's body already.</param>
/// <param name="Template">Its template.</param>
/// <param name="Health">Its health.</param>
/// <param name="HealthMax">Its maximum health (0: unknown).</param>
internal readonly record struct PetSourceReading(bool Alive, bool IsPlayer, bool IsPet, Guid Template, int Health, int HealthMax)
{
    /// <summary>The creature block it was spawned as (its kiln.creatures variant); null: none.</summary>
    public string? Variant { get; init; }
}

/// <summary>The per-character record documents in the world's save, with the receipts of what each staging serialized.</summary>
internal interface IPetStore
{
    bool Available { get; }
    string? Load(CharacterKey key);
    void Write(CharacterKey key, string json);
    void Delete(CharacterKey key);
    event Action<ServiceCharacters.StagingInfo>? Staging;
    event Action<ServiceCharacters.Receipt>? Staged;
    event Action<ServiceCharacters.CommitInfo>? Committed;
}
