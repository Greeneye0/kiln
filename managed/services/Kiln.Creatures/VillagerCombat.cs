// SPDX-License-Identifier: MIT
// Villager combat (since 0.2.0-dev.31.33, mod API 0.2.30; Living Legends' Sidekicks and Vanguards, Marshall): a mod's orders
// to a villager whose template got a combat body in this start (VillagerCombatBlock, kiln.content). Kiln switches his two
// brains, one at a time: a civilian's is the game's villager worker (his enemy brain off: kiln.creatures' villager brain
// gate), a fighter's is the enemy brain of his body (his worker skipped: kiln.routines' hold with SKIP_WORKER). Nothing of
// it moves his home or his bed (never the game's Reset). Kiln never makes a villager fight by itself, and one mod owns a
// villager at a time. The rules are VillagerFights (VillagerFights.cs), over a seam the tests fake.
// Spec: docs/re/villager-combat.md §4-§5; docs: docs/kiln/services/villager-combat.md.
namespace Kiln;

/// <summary>What a villager is doing as far as villager combat goes (<see cref="VillagerCombatSnapshot.Mode"/>).</summary>
public enum VillagerCombatMode
{
    /// <summary>His own life: his routine runs, his enemy brain is off, no hit lands on him and no one targets him. Also a
    /// villager on a <see cref="VillagerFightOrder.Watch"/> while no hostile is near.</summary>
    Civilian,
    /// <summary>His enemy brain fights (his routine is suspended): an order of his mod.</summary>
    Fighting,
    /// <summary>A lethal hit downed him: he lies at 1 health, no hit lands on him (his <see cref="VillagerDownedPolicy"/> says
    /// what comes next).</summary>
    Downed,
}

/// <summary>An order for a villager who fights (<see cref="VillagerCombat.Fight"/>, <see cref="VillagerCombat.Order"/>).</summary>
public abstract record VillagerFightOrder
{
    private VillagerFightOrder() { }

    /// <summary>A Sidekick: he follows <paramref name="Player"/> (the game's own guard order on the player, kept by Kiln),
    /// fights who hurts the player and what the player hits, and is teleported next to the player (Kiln's teleport, never the
    /// game's Reset) when he falls more than <paramref name="CatchUp"/> metres behind. The order ends when the player leaves:
    /// the villager stands down (a civilian again).</summary>
    /// <param name="Player">The player he follows.</param>
    /// <param name="Distance">How close he keeps (metres; above 0, tested 1 to 30).</param>
    /// <param name="CatchUp">How far behind he may fall before the catch-up teleport (metres; 0: never, tested 10 to 500).</param>
    public sealed record Escort(EntityId Player, double Distance = 4, double CatchUp = 40) : VillagerFightOrder;

    /// <summary>A Vanguard who fights from the start: he holds <paramref name="Post"/> and takes on hostiles within
    /// <paramref name="Radius"/> metres of it. Away from the post with no target he walks there (the game's own walk home,
    /// on its navigation grid near players) and stays; after a fight he walks back.</summary>
    /// <param name="Post">Where he stands.</param>
    /// <param name="Radius">How near a hostile has to come before he takes it on (metres; above 0, tested 2 to 100).</param>
    /// <param name="Leash">How far from the post he goes after an enemy (metres in a straight line; at least
    /// <paramref name="Radius"/>). An enemy farther from the post than this he attacks no more, not from where he stands either: he
    /// forgets it, walks back and takes on others. So one that shoots at him from beyond the leash hits him without an answer. A
    /// longer leash, or <see cref="double.PositiveInfinity"/> for no limit, lets him go after it. Before 1.0 he followed any fight
    /// as far as it went.</param>
    public sealed record Hold(WorldPosition Post, double Radius = 15, double Leash = 30) : VillagerFightOrder;

    /// <summary>A Vanguard who lives his own life until a hostile comes within <paramref name="AlertRadius"/> metres of
    /// <paramref name="Post"/>: then he fights (as a <see cref="Hold"/> of the post), and once no hostile was that near for
    /// <paramref name="CalmAfter"/> he is a civilian again and his routine goes on.</summary>
    /// <param name="Post">The place he watches (his home, a gate).</param>
    /// <param name="AlertRadius">How near a hostile comes before he fights (metres; above 0, tested 2 to 100).</param>
    /// <param name="CalmAfter">How long no hostile has to be near before he calms down (0 or more, tested up to 1 hour); zero (the default): 10 seconds.</param>
    public sealed record Watch(WorldPosition Post, double AlertRadius = 25, TimeSpan CalmAfter = default) : VillagerFightOrder;

    /// <summary>He goes for <paramref name="Target"/> (the game's threat, held as his target). When the target is gone or
    /// dead he stands down.</summary>
    /// <param name="Target">What he attacks: an entity hostile to the players' side.</param>
    public sealed record Attack(EntityId Target) : VillagerFightOrder;
}

/// <summary>How a villager fights (<see cref="VillagerCombat.Fight"/>). Values of his fight only: none of them is saved, and
/// <see cref="VillagerCombat.Stand"/> gives his body its own values back.</summary>
public sealed record VillagerFightOptions
{
    /// <summary>The moves he fights with (the player's own sequences): unarmed, sword and shield (the default) and dual daggers
    /// in this build; greatsword and hammer are refused (<see cref="VillagerCombatRefusal.NotCombatReady"/>) until a villager's
    /// body carries the weapon tags their hits need.</summary>
    public VillagerFightStyle Style { get; init; } = VillagerFightStyle.SwordAndShield;

    /// <summary>His level (1 or more, tested 1 to 60; his health follows it). Null: the escorted player's level for an
    /// <see cref="VillagerFightOrder.Escort"/>, else 1.</summary>
    public int? Level { get; init; }

    /// <summary>A factor on his maximum health at his level (above 0, tested 0.1 to 10; the game's enemy scaling applies it at its next update,
    /// which the order forces).</summary>
    public double HealthFactor { get; init; } = 1;

    /// <summary>A factor on the damage he deals (0 or more, tested 0 to 10).</summary>
    public double DamageFactor { get; init; } = 1;

    /// <summary>Enemies may hit him while he fights (and a lethal hit downs him). False: no hit lands on him, and no enemy
    /// targets him.</summary>
    public bool Targetable { get; init; } = true;

    /// <summary>What a lethal hit does: <see cref="VillagerDownedPolicy.Default"/> is down for 20 s at 1 health, then up at a
    /// quarter of his health, a civilian walking home.</summary>
    public VillagerDownedPolicy Downed { get; init; } = VillagerDownedPolicy.Default;

    /// <summary>The distance he keeps and his brain's class (the game's ranged and caster enemies' own: see
    /// <see cref="VillagerFightRange"/>). Null (the default): his brain's own (a melee fighter who closes in). Since 0.2.0-dev.33.3.</summary>
    public VillagerFightRange? Range { get; init; }
}

/// <summary>A villager's fight as Kiln holds it now.</summary>
/// <param name="Villager">The villager.</param>
/// <param name="Mode">Civilian, fighting or downed.</param>
/// <param name="Order">His mod's order (null: none).</param>
/// <param name="Target">His enemy brain's target now (None: none).</param>
/// <param name="Health">His health.</param>
/// <param name="MaxHealth">His maximum health.</param>
/// <param name="Level">His level.</param>
/// <param name="Style">The moves he fights with.</param>
/// <param name="Owner">The mod that gave the order (null: none).</param>
public sealed record VillagerCombatSnapshot(Villager Villager, VillagerCombatMode Mode, VillagerFightOrder? Order,
    EntityId Target, float Health, float MaxHealth, int Level, VillagerFightStyle Style, ModInfo? Owner);

/// <summary>Why <see cref="VillagerCombat"/> did not take an order.</summary>
public enum VillagerCombatRefusal
{
    /// <summary>It was taken.</summary>
    None,
    /// <summary>His template has no combat body in this start (no villager combat block names him), or he is no villager.</summary>
    NotCombatReady,
    /// <summary>A player is talking with him (the game's dialogue): try again once the talk is over. Only
    /// <see cref="VillagerCombat.Fight"/> and <see cref="VillagerCombat.Order"/> answer it; <see cref="VillagerCombat.Stand"/>
    /// never does.</summary>
    Busy,
    /// <summary>The escorted player is not in the world.</summary>
    PlayerOffline,
    /// <summary>He is down and gets up on his own (his policy's time): an order waits for that. (A villager who stays down,
    /// <see cref="VillagerDownedOutcome.StayDown"/>, takes an order and gets up.)</summary>
    Downed,
    /// <summary>Another mod's order holds him: that mod stands him down first.</summary>
    OrderedByAnotherMod,
    /// <summary>Capability <c>villagers.combat</c> is off here (the reason says why).</summary>
    Unavailable,
    /// <summary>Something else (the reason says what): he is gone, his target is gone, he has no order to change.</summary>
    Other,
}

/// <summary>What <see cref="VillagerCombat"/> did with an order.</summary>
/// <param name="Ok">It was taken.</param>
/// <param name="Refusal">Why not (<see cref="VillagerCombatRefusal.None"/> when it was).</param>
/// <param name="Reason">In words, for a log line (empty when it was taken).</param>
public sealed record VillagerCombatResult(bool Ok, VillagerCombatRefusal Refusal, string Reason) : IKilnResult
{
    // since 0.2.0-dev.31.34 (Kiln.Contract.Tests' ConformanceTests): IKilnResult's reason is null when it was taken
    string? IKilnResult.Reason => Ok ? null : Reason;
}

/// <summary>Villager combat: a mod's orders to the game's villagers who can fight in this start (their template got a combat
/// body from a <c>VillagerCombatBlock</c>). Kiln switches a villager between his two brains: as a civilian his routine runs
/// and his enemy brain is off; while he fights his enemy brain moves him and his routine waits. His home and his bed never
/// move (Kiln never sends the game's Reset), and nothing of a fight is saved: after a load he is a civilian, and the mod
/// orders him again. Kiln never makes a villager fight by itself, he never hits players or their allies, and a lethal hit
/// downs him instead of killing him (the game would delete him). One mod owns a villager at a time; its unload stands its
/// fighters down. Server side (a dedicated server, or a game that hosts its world); every client needs the same bodies, which
/// the block's <c>"clients": "mod"</c> asks for. Since mod API 0.2.30.</summary>
/// <example>
/// <code>
/// var r = VillagerCombat.Fight(gunther, new VillagerFightOrder.Escort(player.Entity));   // a Sidekick joins
/// VillagerCombat.Fight(hannah, new VillagerFightOrder.Watch(hannah.Position!.Value));    // a Vanguard watches her home
/// VillagerCombat.Stand(gunther);                                                       // he goes home
/// </code>
/// </example>
[ServerOnly]
[TickThreadOnly]
public static class VillagerCombat
{
    internal const string Capability = "villagers.combat";

    internal static VillagerFights Fights = new(new GameVillagerCombat());

    /// <summary>Why a fight style's moves cannot play on a villager here (<see cref="VillagerMoves.WhyNot"/>: the villager graph's
    /// merge, moves that land; greatsword and hammer in this build); null when they can. A Fight or Order with such a style is
    /// refused (<see cref="VillagerCombatRefusal.NotCombatReady"/>) before anything changes. A seam for the tests.</summary>
    internal static Func<VillagerFightStyle, string?> StyleWhyNot = static s => VillagerMoves.WhyNot(VillagerMoves.Keys[(int)s]);

    /// <summary>The arsenal of a fight style's moves (<see cref="VillagerMoves.Arsenal"/>: the player's own sequences, written on
    /// the first ask; throws when <see cref="StyleWhyNot"/> has a reason). A fighter always gets it: his body's own arsenal (the
    /// companion premade's creature attacks) does not work on a villager's body. A seam for the tests.</summary>
    internal static Func<VillagerFightStyle, Guid> StyleArsenal = static s => VillagerMoves.Arsenal(VillagerMoves.Keys[(int)s]);

    /// <summary>Capability <c>villagers.combat</c>: the death guard (kiln.combat), the villager brain gate (kiln.creatures)
    /// and the worker skip (kiln.routines) are here, and this start made villager combat bodies.</summary>
    public static bool Available => Fights.Unavailable() is null;

    /// <summary>His template got a combat body in this start: he can fight.</summary>
    public static bool CanFight(Villager villager)
    {
        ArgumentNullException.ThrowIfNull(villager);
        return Fights.CanFight(villager);
    }

    /// <summary>His fight now; null when no mod ordered him.</summary>
    public static VillagerCombatSnapshot? Get(Villager villager)
    {
        ArgumentNullException.ThrowIfNull(villager);
        return Fights.Get(villager.Entity);
    }

    /// <summary>Every villager with a fight order now: fighting, downed, or watching a post as a civilian.</summary>
    public static IReadOnlyList<VillagerCombatSnapshot> Fighting => Fights.All();

    /// <summary>He fights: <paramref name="order"/> says how, <paramref name="options"/> with what. His routine is suspended
    /// (a <see cref="VillagerFightOrder.Watch"/> keeps it while no hostile is near), a Follow, Stay or HoldAt of his ends, and
    /// a sleeper or a seated villager gets up first. A second Fight of the same mod is a new order with new options.</summary>
    /// <exception cref="ArgumentNullException">No villager or no order.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A distance, radius or factor outside its range, a position that is not
    /// finite, a style that is not one.</exception>
    /// <exception cref="ArgumentException">A <see cref="VillagerDownedPolicy"/> that cannot be carried out.</exception>
    /// <remarks>A style whose moves cannot play here (greatsword and hammer in this build: their hits need the player's weapon
    /// tag) is refused with <see cref="VillagerCombatRefusal.NotCombatReady"/> and the reason, before anything changes.</remarks>
    [RequiresCapability(Capability)]
    public static VillagerCombatResult Fight(Villager villager, VillagerFightOrder order, VillagerFightOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(villager);
        ArgumentNullException.ThrowIfNull(order);
        return Fights.Fight(villager, order, options ?? new VillagerFightOptions(), ModContext.CurrentMod);
    }

    /// <summary>A new order while he fights (or watches), with his options as they are.</summary>
    /// <exception cref="ArgumentNullException">No villager or no order.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A distance or radius outside its range, a position that is not finite.</exception>
    [RequiresCapability(Capability)]
    public static VillagerCombatResult Order(Villager villager, VillagerFightOrder order)
    {
        ArgumentNullException.ThrowIfNull(villager);
        ArgumentNullException.ThrowIfNull(order);
        return Fights.Order(villager, order, ModContext.CurrentMod);
    }

    /// <summary>He forgets the target he has now (<see cref="VillagerCombatSnapshot.Target"/>): the game's threat memory of it and his
    /// pick go in the coming step (<see cref="CreatureRef.ForgetTarget"/>, under the calling mod), so he picks again from what
    /// else he senses. It is for a target his mod wants gone at once, such as a fleeing deer he keeps re-picking. It does
    /// <b>not</b> stop a re-pick when he sees that animal again: pair it with <c>Factions.RelatePair(villager.Entity, target,
    /// Relation.Neutral, seconds)</c> to keep him off it. A target his mod's own <see cref="VillagerFightOrder.Attack"/> holds stays
    /// his pick (the hold wins). Any villager with a combat body, whichever mod's order holds him. Since 0.2.0-dev.33.2.</summary>
    /// <returns>Ok, also when he has no target (nothing to forget); <see cref="VillagerCombatRefusal.NotCombatReady"/> (no combat
    /// body in this start); <see cref="VillagerCombatRefusal.Unavailable"/> (capability <c>villagers.combat</c> is off, or the game's
    /// target write is not available here: no server world, a build without it); <see cref="VillagerCombatRefusal.Other"/> (he is
    /// gone, or the call is not from mod code).</returns>
    /// <exception cref="ArgumentNullException">No villager.</exception>
    /// <example>
    /// <code>
    /// var snap = VillagerCombat.Get(gunther);
    /// if (snap is { Target.IsNone: false } &amp;&amp; IsPeaceful(snap.Target))
    /// {
    ///     Factions.RelatePair(gunther.Entity, snap.Target, Relation.Neutral, seconds: 30);  // keep him off it
    ///     VillagerCombat.ClearTarget(gunther);                                           // and drop it now
    /// }
    /// </code>
    /// </example>
    [RequiresCapability(Capability)]
    public static VillagerCombatResult ClearTarget(Villager villager)
    {
        ArgumentNullException.ThrowIfNull(villager);
        return Fights.ClearTarget(villager);
    }

    /// <summary>Back to civilian: his enemy brain stops, his routine resumes where he stands, his body's own values come back.
    /// Within his leash (his bed radius + 1 m from home, 51 m for the game's villagers) his routine walks him home; farther out
    /// the game takes him home with its own teleport, as after a Follow. His home and bed are as they were. A downed villager
    /// gets up. Nothing happens for a villager no mod ordered.</summary>
    /// <returns>Ok (also for a villager no mod ordered), or <see cref="VillagerCombatRefusal.OrderedByAnotherMod"/> when another
    /// mod's order holds him. It never answers <see cref="VillagerCombatRefusal.Busy"/>: a player talking with him does not stop
    /// a Stand (only starting a <see cref="Fight"/> or an <see cref="Order"/> can be Busy).</returns>
    /// <exception cref="ArgumentNullException">No villager.</exception>
    public static VillagerCombatResult Stand(Villager villager)
    {
        ArgumentNullException.ThrowIfNull(villager);
        return Fights.Stand(villager.Entity, ModContext.CurrentMod);
    }
}
