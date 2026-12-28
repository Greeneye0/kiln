// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessCombat? _combat;

    /// <summary>The fake kiln.combat state of this harness (null before the constructor set it up).</summary>
    internal CombatFake? CombatFake { get; private set; }

    /// <summary>Health, hits and deaths in this server's fake world as the kit's fake of kiln.combat keeps them: the test
    /// gives entities health, makes "the game" deal a hit, and reads every hit back.</summary>
    public HarnessCombat Combat => _combat ??= new HarnessCombat(this);

    private void StartCombat()
    {
        CombatFake = new CombatFake(this);
        global::Kiln.Combat.TeleportsReported = static () => true;  // the kit reports the respawn's teleport itself (GiveUp)
        // the kit has no kiln.playerstate: a player is downed while the fake has them dead (Players.IsDowned), and the
        // game's respawn sequence never runs (GiveUp is the respawn's teleport)
        var fake = CombatFake;
        global::Kiln.Players.DownedCheck = p => fake.HealthOf(p.Value)?.Dead;
        global::Kiln.Combat.RespawnRunning = static _ => false;
        global::Kiln.Combat.BodyMaterialSource = p => fake.BodyMaterials.TryGetValue(p.Value, out var id) ? id : null;
    }
}

/// <summary>Where a hit is (<see cref="FakeHit.State"/>), as kiln.combat reports it.</summary>
public enum FakeHitState
{
    /// <summary>Waits for the next hit conclusion (the start of the next step).</summary>
    Queued = 0,
    /// <summary>Held for the handlers of <c>EntityHurtEvent</c> / <c>EntityHealEvent</c> this step.</summary>
    Held = 1,
    /// <summary>Applied: the health changed.</summary>
    Applied = 2,
    /// <summary>Not applied: canceled by a handler, the target has no health or is gone, or god mode.</summary>
    Dropped = 3,
}

/// <summary>An entity's health in the fake kiln.combat (<see cref="HarnessCombat.Health"/>).</summary>
public sealed class FakeHealth
{
    internal FakeHealth(int current, int max, bool dead)
    {
        Current = current;
        Max = max;
        Dead = dead;
    }

    /// <summary>Health points now.</summary>
    public int Current { get; }

    /// <summary>The maximum.</summary>
    public int Max { get; }

    /// <summary>Dead: its health fell below 1 (and it was not healed or respawned since).</summary>
    public bool Dead { get; }

    /// <summary>The health, for a log line.</summary>
    public override string ToString() => $"{Current}/{Max}{(Dead ? " (dead)" : "")}";
}

/// <summary>One hit, from a mod (<c>Combat.Damage</c>, <c>Kill</c>) or from the game (<see cref="HarnessCombat.Hit"/>), as it
/// went (<see cref="HarnessCombat.Hits"/>).</summary>
public sealed class FakeHit
{
    private readonly CombatFake.Hit _hit;

    internal FakeHit(CombatFake.Hit hit) => _hit = hit;

    /// <summary>kiln.combat's id of the hit.</summary>
    public ulong Id => _hit.Id;

    /// <summary>The step during which it was dealt or asked for.</summary>
    public ulong Step => _hit.Requested;

    /// <summary>The mod that asked; null for the game's hits (and a call outside any mod).</summary>
    public string? ModId => _hit.Mod;

    /// <summary>A hit of the game (the test's <see cref="HarnessCombat.Hit"/>); false for a mod's.</summary>
    public bool FromGame => _hit.Origin == CombatAbi.OriginGame;

    /// <summary>The target.</summary>
    public EntityId Target => new(_hit.Target);

    /// <summary>The attacker (none when unknown).</summary>
    public EntityId Attacker => new(_hit.Attacker);

    /// <summary>The damage (negative: a healing hit), as the handlers left it.</summary>
    public int Amount => _hit.Amount;

    /// <summary>Where it is.</summary>
    public FakeHitState State => (FakeHitState)_hit.State;

    /// <summary>The target's health before and after, once applied (-1 before).</summary>
    public (int Before, int After) Health => (_hit.Before, _hit.After);

    /// <summary>It took the target from above 0 to 0.</summary>
    public bool KillingBlow => _hit.Killing;

    /// <summary>The hit, for a log line.</summary>
    public override string ToString() => $"hit {Id} step {Step} {(FromGame ? "game" : ModId ?? "kiln")}: {Amount} on {Target}: {State}{(KillingBlow ? " (killing blow)" : "")}";
}

/// <summary>
/// The fake kiln.combat of a harness (<see cref="KilnHarness.Combat"/>): Kiln.Combat's own code (<c>Combat.GetHealth</c>,
/// <c>SetHealth</c>, <c>Heal</c>, <c>Damage</c>, <c>Kill</c>, god mode, <c>EntityHurtEvent</c>, <c>EntityHealEvent</c>,
/// <c>EntityDamagedEvent</c>, <c>EntityDeathEvent</c>, <c>PlayerRespawnEvent</c>, and since 0.2.0-dev.33.23
/// <c>PlayerDownedEvent</c>, <c>PlayerRevivedEvent</c> and <c>PlayerGaveUpEvent</c>, since 0.2.0-dev.33.42 <c>HitBlockedEvent</c> and
/// <c>AttackParriedEvent</c>) runs on it.
/// </summary>
/// <remarks>
/// <para><b>Modelled.</b> Health is what the test gives an entity of the fake world or a fake player
/// (<see cref="SetHealth"/>): the kit does not know the game's values. A hit, a mod's or the game's
/// (<see cref="Hit"/>), applies at the start of the next step, as the engine concludes hits in the step after they were
/// dealt; while a mod has a handler for <c>EntityHurtEvent</c> or <c>EntityHealEvent</c>, the game's hits are held one
/// step for it (the handler can change the amount or cancel, as on a server) and apply at the start of the step after.
/// The damage and the death (health below 1, the killing blow's attacker) reach mods at the next step: a death is what the
/// game's death check finds then, so an entity healed back before it lives. <c>SetHealth</c> to 0 kills without a
/// killer; god mode drops damage hits and keeps 1 health on a set; <c>Heal</c> adds up to the maximum. A mod that unloads
/// takes its hits not yet concluded along (a hit already held for the handlers still applies). A player's health is a
/// component of that player's entity: the next player in the slot has none until the test gives it.</para>
/// <para><b>Not modelled</b> (offline): the game's attributes (<c>combat.attributes</c>), the hold filter, fall damage,
/// regeneration, attribute heals, knockback, loot drops, the game's own damage formulas, armour, hit reactions and kill
/// credit or XP.</para>
/// </remarks>
public sealed class HarnessCombat
{
    private readonly KilnHarness _harness;

    internal HarnessCombat(KilnHarness harness) => _harness = harness;

    private CombatFake Fake => _harness.CombatFake ?? throw new InvalidOperationException("the harness has no combat yet");

    /// <summary>Gives an entity health, as the game's Health component holds it (no event).</summary>
    /// <exception cref="ArgumentException">No such entity, a maximum below 1, or a current value below 0.</exception>
    public void SetHealth(EntityId entity, int current, int max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(current);
        _harness.Run(() => Fake.Give(entity.Value, current, max));
    }

    /// <summary>The entity's health; null when it has none.</summary>
    public FakeHealth? Health(EntityId entity) =>
        _harness.Run(() => Fake.HealthOf(entity.Value)) is { } hp ? new FakeHealth(hp.Current, hp.Max, hp.Dead) : null;

    /// <summary>The game deals a hit: <paramref name="amount"/> damage (negative: a healing hit) on
    /// <paramref name="target"/>. Mods' <c>EntityHurtEvent</c> / <c>EntityHealEvent</c> handlers see it at the next step
    /// and may change or cancel it; it applies at the start of the step after (the next step when no handler holds hits).
    /// Returns the hit's id (<see cref="Hits"/>).</summary>
    /// <exception cref="ArgumentException">An amount of 0.</exception>
    public ulong Hit(EntityId target, int amount, EntityId attacker = default, EntityId source = default)
    {
        if (amount == 0) throw new ArgumentException("a hit of 0 changes nothing", nameof(amount));
        return _harness.Run(() => Fake.GameHit(target.Value, amount, attacker.Value, source.Value));
    }

    /// <summary>The game deals a hit with an explicit impact id (for matching gem and ability impacts in tests).</summary>
    /// <exception cref="ArgumentException">An amount of 0.</exception>
    public ulong HitWithImpact(EntityId target, int amount, EntityId attacker, EntityId source, uint impactId)
    {
        if (amount == 0) throw new ArgumentException("a hit of 0 changes nothing", nameof(amount));
        return _harness.Run(() => Fake.GameHit(target.Value, amount, attacker.Value, source.Value, impactId));
    }

    /// <summary>A dead player (or creature) is alive again with <paramref name="health"/>: <c>PlayerRespawnEvent</c> at the
    /// next step. Where they lay, with no teleport: for a downed player that is a heal (<c>PlayerRevivedEvent</c> of kind
    /// Heal, <c>PlayerGaveUpEvent.WindowSteps</c> steps later); <see cref="GiveUp"/> is the respawn at an altar.</summary>
    /// <exception cref="ArgumentException">The entity has no health.</exception>
    /// <exception cref="InvalidOperationException">It is not dead.</exception>
    public void Respawn(EntityId entity, int health) => _harness.Run(() => Fake.Respawn(entity.Value, health));

    /// <summary>A downed player gives up and respawns (since 0.2.0-dev.33.23), as the game does: it teleports them to
    /// <paramref name="to"/> (their altar or bed; kiln.gameplay's <c>TeleportEvent</c>, posted now) and they are alive
    /// again with <paramref name="health"/>: <c>PlayerRespawnEvent</c> at the next step, <c>PlayerGaveUpEvent</c>
    /// <c>PlayerGaveUpEvent.WindowSteps</c> steps after it (a revive in that window wins). The kit does not move the
    /// player.</summary>
    /// <exception cref="ArgumentException">The entity has no health.</exception>
    /// <exception cref="InvalidOperationException">It is not dead.</exception>
    public void GiveUp(EntityId player, int health, WorldPosition to = default) => _harness.Run(() =>
    {
        var hp = Fake.HealthOf(player.Value) ?? throw new ArgumentException($"entity {player.Value} has no health", nameof(player));
        if (!hp.Dead) throw new InvalidOperationException($"entity {player.Value} is not dead");
        Events.Post(new TeleportEvent { Step = _harness.CurrentStep, Entity = player, Target = to });
        Fake.Respawn(player.Value, health);
    });

    /// <summary>The game's revive of a dead player, as when a friend has finished holding revive (since 0.2.0-dev.33.23):
    /// <paramref name="health"/> back, then at the next step <c>PlayerRespawnEvent</c> (the dead state clears) and
    /// <c>PlayerRevivedEvent</c> (kind Revive) naming <paramref name="reviver"/> (none: a revive without one). A heal of
    /// a downed player (<c>Combat.Heal</c>, <c>SetHealth</c>, <see cref="Respawn"/>) stands them up too, as in the game;
    /// <see cref="GiveUp"/> is a respawn. This is the game's revive event, not <c>Players.Revive</c>: the kit has no fake of
    /// kiln.abilities' programs, so <c>players.revive</c> is offline there and a mod's <c>Players.Revive</c> throws
    /// <c>KilnUnavailableException</c>; a test stands for its outcome with this, and <c>Players.IsDowned</c> reads the
    /// fake's dead state.</summary>
    /// <exception cref="ArgumentException">The entity has no health.</exception>
    /// <exception cref="InvalidOperationException">It is not dead.</exception>
    public void Revive(EntityId player, int health, EntityId reviver = default) =>
        _harness.Run(() => Fake.Revive(player.Value, health, reviver.Value));

    /// <summary>A guard takes a hit of the game's: <c>HitBlockedEvent</c> at the next step. The kit has no guards and no
    /// stamina, so the test says that it was blocked and what it cost; nobody's health or stamina changes. A hit that is not
    /// blocked is <see cref="Hit"/>. Since 0.2.0-dev.33.42.</summary>
    /// <param name="blocker">Who blocked: a fake player or an entity of the fake world.</param>
    /// <param name="attacker">Who hit; none for a trap.</param>
    /// <param name="staminaCost">The stamina the event names.</param>
    /// <param name="guardBroken">The hit also broke the guard (the same event).</param>
    /// <param name="guardMaterial">What was struck: the shield's or the weapon's material.</param>
    /// <param name="sourceMaterial">What hit.</param>
    /// <param name="attacks">The kinds of attack.</param>
    /// <param name="source">The weapon or projectile; the attacker itself when none.</param>
    /// <param name="position">Where they met; the blocker's position when none.</param>
    /// <exception cref="ArgumentException">No blocker.</exception>
    public void Block(EntityId blocker, EntityId attacker = default, int staminaCost = 0, bool guardBroken = false,
        HitMaterial? guardMaterial = null, HitMaterial? sourceMaterial = null, AttackCategories attacks = AttackCategories.Melee,
        EntityId source = default, WorldPosition? position = null)
    {
        if (blocker.IsNone) throw new ArgumentException("somebody has to block", nameof(blocker));
        ArgumentOutOfRangeException.ThrowIfNegative(staminaCost);
        _harness.Run(() => Fake.Block(blocker.Value, attacker.Value, source.IsNone ? attacker.Value : source.Value, staminaCost, guardBroken,
            guardMaterial?.Id ?? 0, sourceMaterial?.Id ?? 0, (byte)attacks, position));
    }

    /// <summary>Somebody parries an attack: <c>AttackParriedEvent</c> at the next step, and no hit, as in the game. Since
    /// 0.2.0-dev.33.42.</summary>
    /// <param name="parrier">Who parries.</param>
    /// <param name="attacker">Whose attack it is.</param>
    /// <param name="staminaDrain">The stamina drain the event names.</param>
    /// <exception cref="ArgumentException">No parrier.</exception>
    public void Parry(EntityId parrier, EntityId attacker, int staminaDrain = 0)
    {
        if (parrier.IsNone) throw new ArgumentException("somebody has to parry", nameof(parrier));
        ArgumentOutOfRangeException.ThrowIfNegative(staminaDrain);
        _harness.Run(() => Fake.Parry(parrier.Value, attacker.Value, staminaDrain));
    }

    /// <summary>Says what a player's body is made of (<c>Combat.BodyMaterial</c>). The kit does not work it out from the armour a
    /// fake player wears: until a test says it, it can't be read (null). Since Kiln 1.0.</summary>
    /// <param name="player">The player's entity.</param>
    /// <param name="material">The material; null: it can't be read.</param>
    /// <exception cref="ArgumentException">No player.</exception>
    public void SetBodyMaterial(EntityId player, HitMaterial? material)
    {
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        _harness.Run(() =>
        {
            if (material is { } m) Fake.BodyMaterials[player.Value] = m.Id;
            else Fake.BodyMaterials.Remove(player.Value);
        });
    }

    /// <summary>Every hit, mods' and the game's, in the order they were dealt.</summary>
    public IReadOnlyList<FakeHit> Hits => _harness.Run(() => (IReadOnlyList<FakeHit>)[.. Fake.Hits.Select(h => new FakeHit(h))]);
}
