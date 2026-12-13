// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>The fake creature attack speed of this harness (kiln.combat.speed's creature members): the creature bodies
    /// Kiln can follow, the rates Kiln.CreatureAttackSpeed gave the native service, the attacks creatures play. Since
    /// 0.2.0-dev.33.</summary>
    public HarnessCreatureAttackSpeed CreatureAttackSpeed => new(this);
}

/// <summary>
/// The fake creature attack speed of a harness (<see cref="KilnHarness.CreatureAttackSpeed"/>): Kiln.Combat's
/// <c>CreatureAttackSpeed</c> runs on it unchanged. Since 0.2.0-dev.33.
/// </summary>
/// <remarks>
/// <para><b>Modelled.</b> The bodies of kiln.world's lifetime ledger: a creature the test <see cref="Place"/>s has one;
/// <see cref="Respawn"/> gives its id to another body (a value set for the last one is gone), <see cref="Remove"/> ends it
/// (ids Kiln cannot follow are ignored by <c>Set</c>). <see cref="Rate"/> is what Kiln gave the native service for the
/// creature's body (each mod's value multiplied), <see cref="Pushes"/> how often. An <see cref="Attack"/> is one attack the
/// creature plays: the authority lists it (and the kiln:speed relay sends it) while the body has a rate. The parts follow
/// the harness's side: the authority with a server world (a dedicated server or a hosting client), a game client's
/// presentation (a joined client has no server world: no authority part); the rows <c>combat.creature_speed</c> and
/// <c>combat.creature_speed.client</c> can be switched off.</para>
/// <para><b>Not modelled.</b> The game's sequence clocks and animation graphs (nothing is timed), which of a creature's
/// sequences are attacks (its arsenal), a game client's playback of the relayed instances (the kit has no kiln.client:
/// a hosting or joined harness runs Kiln.CreatureAttackSpeed as a server's), the players' action speed.</para>
/// </remarks>
public sealed class HarnessCreatureAttackSpeed(KilnHarness harness)
{
    private CreatureSpeedFakeState State => KitFakes.State<CreatureSpeedFakeState>(harness);

    /// <summary>A readable name for this fake (test output).</summary>
    public string DisplayName => "Creature attack speed (test kit)";

    /// <summary>A creature body Kiln can follow, with the id <paramref name="creature"/> (not a player's 1..1023). Placing
    /// an id that has a body keeps it.</summary>
    /// <returns>A ref without a spawn serial (the kit's entity source does not know it): the body is the ledger's.</returns>
    public EntityRef Place(EntityId creature)
    {
        Check(creature);
        var s = State;
        lock (s.Lock)
            if (!s.Bodies.ContainsKey(creature.Value))
                s.Bodies[creature.Value] = s.NextIncarnation++;
        return new EntityRef(creature, 0);
    }

    /// <summary>The creature died and its id came back for another body: values set for the last body are gone at Kiln's
    /// next body check (every 30 steps) and read 1.0 at once.</summary>
    public EntityRef Respawn(EntityId creature)
    {
        Check(creature);
        var s = State;
        lock (s.Lock)
        {
            s.Bodies[creature.Value] = s.NextIncarnation++;
            s.Attacks.Remove(creature.Value);
        }
        return new EntityRef(creature, 0);
    }

    /// <summary>The creature's body is gone (despawned, unloaded).</summary>
    public void Remove(EntityId creature)
    {
        var s = State;
        lock (s.Lock)
        {
            s.Bodies.Remove(creature.Value);
            s.Attacks.Remove(creature.Value);
        }
    }

    /// <summary>The rate the native service holds for the creature's current body (1.0 when none).</summary>
    public double Rate(EntityId creature)
    {
        var s = State;
        lock (s.Lock)
            return s.Rows.TryGetValue(creature.Value, out var r) && s.Bodies.TryGetValue(creature.Value, out var inc) && inc == r.Incarnation
                ? r.Rate
                : 1.0;
    }

    /// <summary>How many creatures have a rate in the native table now.</summary>
    public int Rows
    {
        get
        {
            var s = State;
            lock (s.Lock) return s.Rows.Count;
        }
    }

    /// <summary>How many times Kiln gave the native service a new table.</summary>
    public int Pushes
    {
        get
        {
            var s = State;
            lock (s.Lock) return s.Pushes;
        }
    }

    /// <summary>The creature starts an attack (one of its arsenal's sequences, <paramref name="sequence"/>: any nonzero
    /// id); it replaces the attack it played. Listed by the authority while the body has a rate.</summary>
    public void Attack(EntityId creature, uint sequence)
    {
        Check(creature);
        if (sequence == 0) throw new ArgumentOutOfRangeException(nameof(sequence), "a sequence id is not 0");
        var s = State;
        lock (s.Lock)
        {
            if (!s.Bodies.ContainsKey(creature.Value)) throw new InvalidOperationException($"{creature} has no body: Place it first");
            s.Attacks[creature.Value] = (sequence, s.NextTrigger++);
        }
    }

    /// <summary>The creature's attack ended (or was interrupted).</summary>
    public void EndAttack(EntityId creature)
    {
        var s = State;
        lock (s.Lock) s.Attacks.Remove(creature.Value);
    }

    /// <summary>While true, kiln.world's lifetime ledger has no answer (it is being written): a <c>Set</c> throws
    /// <see cref="KilnUnavailableException"/> and <c>Get</c> returns 1 until the body can be confirmed.</summary>
    public bool Busy
    {
        get
        {
            var s = State;
            lock (s.Lock) return s.Busy;
        }
        set
        {
            var s = State;
            lock (s.Lock) s.Busy = value;
        }
    }

    private static void Check(EntityId creature)
    {
        if (creature.IsNone || creature.IsPlayer)
            throw new ArgumentOutOfRangeException(nameof(creature), creature, "a creature's id: not none and not a player's (1..1023)");
    }
}
