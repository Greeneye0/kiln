// SPDX-License-Identifier: MIT
// Combat.OnCost and Combat.OnRegen (0.2.0-dev.32.37): the game's usage costs (stamina, mana, fuel, special ability) and
// regeneration rates (health, stamina, mana, body heat), read and changed where the game computes them. The native side
// is kiln.combat.resources (native/core/abi/services/kiln_combat_resources.h, native/services/combat/costregen.cpp): a
// mid link at the exit of the game's cost reader and one in its shared regeneration ramp.
using System.Runtime.CompilerServices;
using System.Reflection;
namespace Kiln;

/// <summary>Which pool a usage cost takes from (<see cref="CostEvent.Resource"/>). Since 0.2.0-dev.32.37.</summary>
public enum CostResource
{
    /// <summary>A cost config Kiln does not name: <see cref="CostEvent.ConfigId"/> says which.</summary>
    Other = 0,
    /// <summary>Stamina (the item's or the action's StaminaCost).</summary>
    Stamina = 1,
    /// <summary>Mana (ManaCost, after the game's ManaCostMod).</summary>
    Mana = 2,
    /// <summary>The fuel a tool or a light uses.</summary>
    Fuel = 3,
    /// <summary>Fuel charges.</summary>
    FuelCharges = 4,
    /// <summary>The special ability charge.</summary>
    SpecialAbility = 5,
}

/// <summary>The <see cref="CostResource"/> values and their names. Since 0.2.0-dev.32.37.</summary>
public static class CostResources
{
    private static readonly CostResource[] Values = Enum.GetValues<CostResource>();
    private static readonly string[] Names = ["Other cost", "Stamina", "Mana", "Fuel", "Fuel charges", "Special ability"];

    /// <summary>Every cost resource.</summary>
    public static IReadOnlyList<CostResource> All => Values;

    /// <summary>The resource's readable name ("Stamina", "Mana", "Special ability"); never null: a value outside the enum
    /// reads "Cost resource n".</summary>
    public static string DisplayNameOf(CostResource resource) =>
        (uint)resource < (uint)Names.Length ? Names[(int)resource] : $"Cost resource {(int)resource}";

    extension(CostResource resource)
    {
        /// <summary>The resource's readable name; never null (<see cref="DisplayNameOf"/>).</summary>
        public string DisplayName => DisplayNameOf(resource);
    }
}

/// <summary>A handler of <see cref="Combat.OnCost"/>: reads one usage cost the game is about to pay or check and may
/// change its <see cref="CostEvent.Amount"/>. Since 0.2.0-dev.32.37.</summary>
public delegate void CostHandler(ref CostEvent cost);

/// <summary>One usage cost as the game reads it (<see cref="Combat.OnCost"/>): who pays, from which pool, the game's
/// amount, and the <see cref="Amount"/> the game pays or checks. Valid only inside the handler. Since
/// 0.2.0-dev.32.37.</summary>
/// <remarks>
/// <para>The game reads every cost of an action through one function: the sequence event's own cost if it has one, else
/// its cost item's (a spell, a wand, an ability's cost item), ManaCost already times the payer's ManaCostMod. The same
/// read serves the can-afford check before an action starts and the payment, so both see what the handlers decide; and
/// the payment takes the very amount its check answered (see <see cref="Combat.OnCost"/>).</para>
/// <para>A handler that changes nothing leaves the game's number as it was. There is no Kiln-side limit: 0 makes an
/// action free, a negative amount gives the pool back.</para>
/// </remarks>
public readonly unsafe ref struct CostEvent
{
    private readonly ResourcesNative.CostRead* _r;

    internal CostEvent(ResourcesNative.CostRead* r) => _r = r;

    /// <summary>Who pays: the payer's entity on a payment; on a check, the player whose pools the game checks (among the
    /// world's players and the client's local player). <see cref="EntityId.None"/> when Kiln cannot tell (a creature's
    /// check).</summary>
    public EntityId Entity => (_r->Flags & ResourcesNative.FlagEntity) != 0 ? new EntityId(_r->Entity) : EntityId.None;
    /// <summary>The pool the cost takes from.</summary>
    public CostResource Resource => (CostResource)_r->Resource;
    /// <summary>The game's config id of the cost (the impactValues entry: ManaCost 0xaf236ece, StaminaCost 0x727d7f78,
    /// ...): what <see cref="Resource"/> is when it reads <see cref="CostResource.Other"/>.</summary>
    public uint ConfigId => _r->ConfigId;
    /// <summary>True on a payment the handlers decide: the pool is lowered by <see cref="Amount"/> right after. A payment
    /// that follows a can-afford check of the same cost takes the check's answer and does not reach the handlers, so this
    /// is true only for payments no check came before (a creature's, a sequence that does not check, a long channel's
    /// later payments). False on the check (and any other read of a cost).</summary>
    public bool IsPayment => (_r->Flags & ResourcesNative.FlagPayment) != 0;
    /// <summary>True when <see cref="Item"/> names the cost item.</summary>
    public bool HasItem => (_r->Flags & ResourcesNative.FlagItem) != 0;
    /// <summary>The cost item on a payment the handlers decide (<see cref="IsPayment"/>: the spell a staff casts, the wand,
    /// an ability's cost item); default when the sequence event pays with its own cost, and on a check (the game's check
    /// does not pass it). A per-item rule for players therefore reads the player's held item from
    /// <see cref="Entity"/>, which every read has, so that the check and the payment answer alike.</summary>
    public ItemId Item => HasItem ? new ItemId(_r->ItemId) : default;
    /// <summary>What the game read, in its own unit (whole points; ManaCost already times ManaCostMod).</summary>
    public int GameAmount => _r->GameAmount;
    /// <summary>What the game pays or checks: starts at <see cref="GameAmount"/>, or at what the handler before this one
    /// left.</summary>
    public int Amount
    {
        get => _r->Amount;
        set => _r->Amount = value;
    }

    /// <summary>"Mana 53 -> 26 (payment, entity 3, item 0x...)".</summary>
    public override string ToString() =>
        $"{Resource.DisplayName} {GameAmount} -> {Amount} ({(IsPayment ? "payment" : "check")}, {Entity}{(HasItem ? $", item {Item}" : "")})";
}

/// <summary>A pool the game regenerates (<see cref="RegenEvent.Pool"/>). Since 0.2.0-dev.32.37.</summary>
public enum RegenPool
{
    /// <summary>Health.</summary>
    Health = 1,
    /// <summary>Stamina.</summary>
    Stamina = 2,
    /// <summary>Mana.</summary>
    Mana = 3,
    /// <summary>Body heat (warmth).</summary>
    BodyHeat = 4,
}

/// <summary>The <see cref="RegenPool"/> values and their names. Since 0.2.0-dev.32.37.</summary>
public static class RegenPools
{
    private static readonly RegenPool[] Values = Enum.GetValues<RegenPool>();
    private static readonly string[] Names = ["Health", "Stamina", "Mana", "Body heat"];

    /// <summary>Every pool <see cref="Combat.OnRegen"/> sees.</summary>
    public static IReadOnlyList<RegenPool> All => Values;

    /// <summary>The pool's readable name ("Health", "Body heat"); never null: a value outside the enum reads
    /// "Pool n".</summary>
    public static string DisplayNameOf(RegenPool pool) =>
        pool >= RegenPool.Health && pool <= RegenPool.BodyHeat ? Names[(int)pool - 1] : $"Pool {(int)pool}";

    extension(RegenPool pool)
    {
        /// <summary>The pool's readable name; never null (<see cref="DisplayNameOf"/>).</summary>
        public string DisplayName => DisplayNameOf(pool);
    }
}

/// <summary>A handler of <see cref="Combat.OnRegen"/>: reads one regeneration step and may change its
/// <see cref="RegenEvent.Rate"/>. Since 0.2.0-dev.32.37.</summary>
public delegate void RegenHandler(ref RegenEvent step);

/// <summary>One step of a pool's regeneration (<see cref="Combat.OnRegen"/>): whose pool, the game's rate now, and the
/// <see cref="Rate"/> the game applies. Valid only inside the handler. Since 0.2.0-dev.32.37.</summary>
/// <remarks>
/// <para>The game regenerates health, stamina, mana and body heat the same way: nothing until the pool's recharge delay
/// has passed since it last dropped, then a rate that ramps up smoothly to Recharge x the pool's RechargeMod x the
/// balancing table's factor (0.2 for players), times the step's seconds, gathered until a whole point is added.
/// <see cref="GameRate"/> is that rate at this moment, ramp included, in points per second.</para>
/// <para>Not called while the delay runs, for a pool whose Recharge is 0 or less (so a handler cannot start regeneration
/// the game has none of), and for a full mana pool.</para>
/// </remarks>
public readonly unsafe ref struct RegenEvent
{
    private readonly ResourcesNative.RegenStep* _s;

    internal RegenEvent(ResourcesNative.RegenStep* s) => _s = s;

    /// <summary>Whose pool regenerates.</summary>
    public EntityId Entity => new(_s->Entity);
    /// <summary>Which pool.</summary>
    public RegenPool Pool => (RegenPool)_s->Pool;
    /// <summary>The game's rate this step, in points per second (the ramp, the pool's RechargeMod and the balancing factor
    /// included).</summary>
    public float GameRate => _s->GameRate;
    /// <summary>The rate the game applies this step, in points per second: starts at <see cref="GameRate"/>, or at what
    /// the handler before this one left. 0 stops regeneration for the step; NaN keeps the game's rate. Kept to what the
    /// game's ramp can represent (a safety limit, not a rule): it only fills (each pool program adds the gathered whole
    /// points once they reach 1), so a rate below 0 is 0 (it cannot drain; lower the pool through an attribute or a hit
    /// instead), and a rate so large that one step would add more than 2^30 points is kept at that.</summary>
    public float Rate
    {
        get => _s->Rate;
        set => _s->Rate = value;
    }
    /// <summary>The step's length in seconds (the game multiplies <see cref="Rate"/> by it).</summary>
    public float DeltaSeconds => _s->Seconds;

    /// <summary>"Mana of 3: 1 -> 1.5 /s".</summary>
    public override string ToString() => $"{Pool.DisplayName} of {Entity}: {GameRate:0.###} -> {Rate:0.###} /s";
}

public static unsafe partial class Combat
{
    /// <summary>Runs <paramref name="handler"/> on every usage cost the game reads (stamina, mana, fuel, special ability)
    /// for an action: it may change the <see cref="CostEvent.Amount"/> the game pays, and the one it checks before the
    /// action starts. Dispose the handle to stop, or it ends when the mod unloads. Since 0.2.0-dev.32.37.</summary>
    /// <remarks>
    /// <para>Kiln provides the cost and takes the amount back; the formula is the mod's. With no handler, or handlers that
    /// change nothing, every cost is the game's own. Several handlers chain by <paramref name="priority"/> (highest first,
    /// then in the order they were added); each sees the amount the previous one left. A handler that throws is skipped
    /// for that cost (logged three times).</para>
    /// <para>One answer for the check and the payment: the game checks an action's costs before it starts (the handlers
    /// decide that amount) and pays them at the action's cost event. Kiln keeps each check's answer, per player, cost and
    /// game amount, and the payment of that cost within 5 seconds takes it without asking the handlers again, so a player
    /// is never charged differently from what was checked, even by a handler that rolls a chance or reads a value that
    /// changed in between. A payment with no check before it (a creature's, a long channel's later payments) asks the
    /// handlers itself, with <see cref="CostEvent.IsPayment"/> true and the cost item in <see cref="CostEvent.Item"/>.
    /// The check has no item: key a per-item rule on the entity's held item, not on <see cref="CostEvent.Item"/>.</para>
    /// <para>Threads: the handler runs synchronously on the game's job worker that reads the cost, inside the world's
    /// step, possibly on several workers at once. Keep it short; it must not block or call tick-thread API (read
    /// attributes and your own state; queue other work with <c>Context.Scheduler.Post</c>). A call over 0.2 ms is
    /// counted and logged.</para>
    /// <para>Where it runs: the server world pays (a dedicated server, or the host of a local game), so the server's
    /// handler decides what is paid. Each client also checks costs for its own player before it starts an action (its
    /// prediction): a client with the mod runs the handler there too, for its local player; a client without it checks
    /// the game's number. So with a lower cost, a player on a client without the mod can start the action only once the
    /// game's own cost is affordable (the server then charges the lower amount); with a higher cost, that client may start
    /// an action the server then refuses. Ship the mod to clients (a both-sides mod) when the difference matters.</para>
    /// <para>Not seen here: the stamina the game drains over time (sprinting, gliding, climbing, swimming) and mana a
    /// program changes directly; those are not usage costs. Capability <c>combat.cost</c>: off when the game build's cost
    /// reader does not match (sigdb), with the reason.</para>
    /// </remarks>
    /// <param name="handler">The handler.</param>
    /// <param name="priority">Higher runs first.</param>
    /// <returns>Dispose to remove the handler. Since 1.0, a call from a mod that has unloaded adds nothing, and the handle
    /// does nothing.</returns>
    /// <exception cref="KilnUnavailableException"><c>combat.cost</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// // the mod's own "attunement" stat (0.1 = 10 % off mana costs), read by its own function
    /// Combat.OnCost((ref CostEvent e) =>
    /// {
    ///     if (e.Resource == CostResource.Mana) e.Amount = (int)(e.Amount * (1 - Attunement(e.Entity)));
    /// });
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability("combat.cost")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnCost(CostHandler handler, int priority = 0)
    {
        var calling = Assembly.GetCallingAssembly();
        ArgumentNullException.ThrowIfNull(handler);
        if (!ModContext.TryCallerOrRetired("Combat.OnCost", calling, out var mod, handler)) return InertHandle.Instance;
        Used();
        Services.RequireTickThread("Combat.OnCost");
        return CostDispatch.Handlers.Add(handler, priority, mod);
    }

    /// <summary>Runs <paramref name="handler"/> on every regeneration step of health, stamina, mana and body heat: it may
    /// change the <see cref="RegenEvent.Rate"/> the game applies. Dispose the handle to stop, or it ends when the mod
    /// unloads. Since 0.2.0-dev.32.37.</summary>
    /// <remarks>
    /// <para>Kiln provides the step and takes the rate back; the formula is the mod's. With no handler, or handlers that
    /// change nothing, every step is the game's own. Several handlers chain by <paramref name="priority"/> (highest first,
    /// then in the order they were added); each sees the rate the previous one left. A handler that throws is skipped for
    /// that step (logged three times).</para>
    /// <para>Threads: the handler runs synchronously on the game's job worker that runs the pool's program, inside the
    /// world's step, possibly on several workers at once and for every regenerating entity (creatures too) each step. Keep
    /// it short and do not block; a call over 0.2 ms is counted and logged.</para>
    /// <para>Where it runs: the server world (a dedicated server, or the host of a local game) regenerates the pools, and
    /// they replicate to every client, so the server's handler decides; clients see the result whether they have the mod
    /// or not. A client with the mod runs the handler too wherever its own world runs a pool's program for its player (its
    /// prediction); the server's pools are what count.</para>
    /// <para>Health: kiln.combat's own regeneration events come after this rate. The whole points it makes are what
    /// <see cref="EntityHealEvent"/> reports with <see cref="HealCause.Regeneration"/> in the next Pre, where a heal
    /// handler may still change or cancel them. Capability <c>combat.regen_rate</c>: off when the game build's ramp does
    /// not match (sigdb), with the reason.</para>
    /// </remarks>
    /// <param name="handler">The handler.</param>
    /// <param name="priority">Higher runs first.</param>
    /// <returns>Dispose to remove the handler. Since 1.0, a call from a mod that has unloaded adds nothing, and the handle
    /// does nothing.</returns>
    /// <exception cref="KilnUnavailableException"><c>combat.regen_rate</c> is off here.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// // the mod's own "vigor" stat (0.5 = mana regenerates 50 % faster), read by its own function
    /// Combat.OnRegen((ref RegenEvent e) =>
    /// {
    ///     if (e.Pool == RegenPool.Mana) e.Rate *= 1 + Vigor(e.Entity);
    /// });
    /// </code></example>
    [TickThreadOnly]
    [RequiresCapability("combat.regen_rate")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable OnRegen(RegenHandler handler, int priority = 0)
    {
        var calling = Assembly.GetCallingAssembly();
        ArgumentNullException.ThrowIfNull(handler);
        if (!ModContext.TryCallerOrRetired("Combat.OnRegen", calling, out var mod, handler)) return InertHandle.Instance;
        Used();
        Services.RequireTickThread("Combat.OnRegen");
        return RegenDispatch.Handlers.Add(handler, priority, mod);
    }
}
