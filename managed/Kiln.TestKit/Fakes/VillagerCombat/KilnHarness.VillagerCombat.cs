// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessVillagerCombat? _villagerCombat;

    /// <summary>The kit's fake game side of villager combat in this harness: the villagers, players and hostiles a test adds
    /// for a mod's <c>VillagerCombat</c> calls, and what Kiln did with each villager's brains. Since 0.2.0-dev.31.33.</summary>
    public HarnessVillagerCombat VillagerCombat => _villagerCombat ??= new HarnessVillagerCombat(this);
}

/// <summary>
/// The fake game side of villager combat in a harness (<see cref="KilnHarness.VillagerCombat"/>): Kiln.Creatures' own rules
/// (<c>VillagerCombat.Fight</c>, <c>Order</c>, <c>Stand</c>, <c>ClearTarget</c>, <c>Get</c>, <c>Fighting</c>, the four events) run on it. Since
/// 0.2.0-dev.31.33.
/// </summary>
/// <remarks>
/// <para><b>Modelled.</b> Each villager's two brains as Kiln switches them (<see cref="WorkerSkipped"/>, <see cref="BrainOn"/>)
/// and his guard mode (<see cref="GuardMode"/>); one mod owns a villager; a mod's unload stands its fighters down; a downing
/// (<see cref="Down"/>) lasts its policy's time on the harness's virtual clock (steps x <c>WallDeltaMs</c>), then he is up at
/// his recover health; a Watch's alarm comes from the hostiles near its post (checked once a second); an escort ends when its
/// player is removed, an attack when its target is killed.</para>
/// <para><b>Not modelled</b> (offline): the game's brains themselves (no one walks, fights or is hit), the moves, catch-up
/// teleports, the capability row (<c>VillagerCombat.Available</c> is true unless <see cref="SetUnavailable"/>).</para>
/// <para><b>Styles.</b> As the build has them: a style whose moves cannot land on a villager (greatsword and hammer in this
/// build: their hits need a weapon tag) is refused with <c>NotCombatReady</c> and the build's reason; the others play, as in a
/// start whose villager graph got the player's combat moves.</para>
/// </remarks>
public sealed class HarnessVillagerCombat
{
    private readonly KilnHarness _harness;

    internal HarnessVillagerCombat(KilnHarness harness) => _harness = harness;

    private VillagerCombatState State => VillagerCombatFake.StateOf(_harness);

    private VillagerCombatState.V Of(Villager v) =>
        State.Villagers.TryGetValue(v.Entity, out var x) ? x : throw new ArgumentException($"villager {v.Entity} was not added to this harness", nameof(v));

    /// <summary>Adds a villager at <paramref name="at"/>; with <paramref name="combatBody"/> his template got a combat body in
    /// this start (<c>VillagerCombat.CanFight</c>).</summary>
    public Villager AddVillager(WorldPosition at, bool combatBody = true, int health = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(health, 1);
        var e = State.NewEntity();
        var v = new Villager(e, 0x10000000u + e.Value);
        State.Villagers[e] = new VillagerCombatState.V { Villager = v, Body = combatBody, At = at, Health = health, MaxHealth = health };
        return v;
    }

    /// <summary>The villager's own state (his worker's: <c>Sleep</c>, <c>WaitingCloseToPlayer</c> while a player talks with
    /// him, ...).</summary>
    public void SetState(Villager villager, VillagerState state) => Of(villager).State = state;

    /// <summary>A player in the world at <paramref name="at"/>, of <paramref name="level"/> (an escort's default level).</summary>
    public void AddPlayer(EntityId player, WorldPosition at, int level = 1) => State.Players[player] = (at, level);

    /// <summary>The player leaves the world.</summary>
    public void RemovePlayer(EntityId player) => State.Players.Remove(player);

    /// <summary>A creature hostile to the players' side at <paramref name="at"/>.</summary>
    public EntityId AddHostile(WorldPosition at)
    {
        var e = State.NewEntity();
        State.Foes[e] = at;
        return e;
    }

    /// <summary>The hostile dies (it stays where it was, dead).</summary>
    public void Kill(EntityId hostile) => State.Dead.Add(hostile);

    /// <summary>The hostile is gone from the world.</summary>
    public void RemoveHostile(EntityId hostile) => State.Foes.Remove(hostile);

    /// <summary>A lethal hit downs the villager (kiln.combat's guard keeps him at 1 health); his policy says what follows.
    /// Runs on the tick thread (the events are posted there).</summary>
    public void Down(Villager villager, EntityId attacker = default)
    {
        var v = Of(villager);
        _harness.Call(() => State.Down(v, attacker));
    }

    /// <summary>VillagerCombat answers <c>Unavailable</c> with <paramref name="reason"/>; null: on again.</summary>
    public void SetUnavailable(string? reason) => State.Off = reason;

    /// <summary>His villager worker is skipped now (he fights or lies downed).</summary>
    public bool WorkerSkipped(Villager villager) => Of(villager).WorkerSkipped;

    /// <summary>His enemy brain is on now.</summary>
    public bool BrainOn(Villager villager) => Of(villager).BrainOn;

    /// <summary>His mode in kiln.combat's guard now.</summary>
    public VillagerCombatMode GuardMode(Villager villager) => Of(villager).Guard;

    /// <summary>His health now.</summary>
    public int Health(Villager villager) => Of(villager).Health;

    /// <summary>What Kiln asked of the game, in order (worker, brain, goto, values, orders).</summary>
    public IReadOnlyList<string> Calls => State.Calls;
}
