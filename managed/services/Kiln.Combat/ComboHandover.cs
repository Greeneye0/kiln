// SPDX-License-Identifier: MIT
// Kiln.ComboHandover (since 0.2.0-dev.33.42): per-player factor on combo follow-up hand-over time
// (keen::actor::SetActionOportunity followUpTime -> FollowUp.localExecutionTime) without scaling the running swing's action clock or animation graph.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Which follow-up triggers of a combo (<c>keen::actor::SetActionOportunity.triggeredBy</c>) a
/// <see cref="ComboHandover"/> factor applies to. Since 0.2.0-dev.33.42.</summary>
[Flags]
public enum ComboHandoverTrigger
{
    /// <summary>No triggers.</summary>
    None = 0,
    /// <summary>Light attack follow-ups (<c>Primary</c>, <c>Primary_Tap</c>, <c>Primary_Hold</c>).</summary>
    Primary = 1 << 0,
    /// <summary>Heavy attack follow-ups (<c>Heavy</c>).</summary>
    Heavy = 1 << 1,
    /// <summary>Special ability follow-ups (<c>SpecialAbility</c>).</summary>
    Special = 1 << 2,
    /// <summary>Any other <c>SetActionOportunity</c> trigger (such as <c>Secondary</c>, <c>Tool</c>, <c>Evade</c> or <c>Block</c>).</summary>
    Other = 1 << 3,
    /// <summary>Light and heavy attack follow-ups (<see cref="Primary"/> | <see cref="Heavy"/>).</summary>
    Attacks = Primary | Heavy,
    /// <summary>Every follow-up trigger.</summary>
    All = Primary | Heavy | Special | Other,
}

/// <summary>An effective combo hand-over factor changed (<see cref="ComboHandover.Changed"/>). Since 0.2.0-dev.33.42.</summary>
/// <param name="Player">The player whose factor changed.</param>
/// <param name="Trigger">The single trigger bucket whose factor changed.</param>
/// <param name="Factor">The new effective player-layer factor (every mod's value multiplied).</param>
public readonly record struct ComboHandoverChanged(EntityId Player, ComboHandoverTrigger Trigger, double Factor);

/// <summary>Which parts of <see cref="ComboHandover"/> work in this game (capability <c>combat.combo_handover</c>).
/// Since 0.2.0-dev.33.42.</summary>
/// <param name="Authority">The server world (dedicated server or host) scales <c>FollowUp.localExecutionTime</c>.</param>
/// <param name="Prediction">A joined client applies the server's factors to its own player's prediction.</param>
/// <param name="WeaponCategories">The game's weapon categories are known here, so category layers apply.</param>
/// <param name="Reason">Why a part is off, or null.</param>
public sealed record ComboHandoverStatus(bool Authority, bool Prediction, bool WeaponCategories, string? Reason);

/// <summary>Per-player multiplier on the time until the next swing of a combo may start
/// (<c>keen::actor::SetActionOportunity.followUpTime</c> written into <c>FollowUp.localExecutionTime</c>) without
/// speeding up the running swing itself. Since 0.2.0-dev.33.42.</summary>
/// <remarks>
/// <para>A factor of <c>1.0</c> keeps the game's own hand-over time. Values below <c>1.0</c> allow the next swing
/// earlier (for example <c>0.7</c> hands over at 70 % of the game's wait; <c>0.0</c> hands over as soon as the
/// opportunity registers). Values above <c>1.0</c> delay the hand-over.</para>
/// <para>Kiln imposes no balance floor or cap: any finite factor <c>&gt;= 0.0</c> is accepted. A factor that places
/// hand-over before the running swing's hit window (<c>SpawnImpact</c>) is allowed: if the player queues the next swing,
/// the running swing is cut off at the earlier hand-over and its remaining events, including any later hit window, do
/// not run. Factors above <c>10.0</c> are accepted with a one-time log warning.</para>
/// <para>Across mods, factors multiply at each layer (player-or-default x weapon-category-or-default x item). A mod's
/// per-player value overrides that mod's own default for that player. A mod's values and handlers end automatically when
/// it unloads, and a player's values end when that player leaves.</para>
/// <para>Applies in both the server world (authority) and joined Kiln clients' prediction via the <c>kiln:speed</c>
/// channel. Clients older than 0.2.0-dev.33.42 ignore the combo hand-over message and predict the game's timing while the server stays
/// authoritative. Does not change <see cref="ActionSpeed.GameComboSpeedOf"/> (which reads static weapon sequence data).
/// Composes with weapon chains retimed by <c>WeaponMoves</c> by multiplying the retimed <c>followUpTime</c>.</para>
/// </remarks>
public static class ComboHandover
{
    /// <summary>Combo hand-over scaling works in this game (server, host or joined client).</summary>
    [AnyThread]
    public static bool Available => ComboHandoverState.Available;

    /// <summary>Which parts work here, with the reason for any that don't.</summary>
    [AnyThread]
    public static ComboHandoverStatus Status => ComboHandoverState.ReadStatus();

    /// <summary>Sets this mod's default factor for every player, now and later joins. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is negative, NaN or infinite, or
    /// <paramref name="triggers"/> is <see cref="ComboHandoverTrigger.None"/> or has unknown bits.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetDefault(double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) =>
        ComboHandoverState.Write(nameof(SetDefault), null, factor, triggers, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's default factor for <paramref name="triggers"/>. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearDefault(ComboHandoverTrigger triggers = ComboHandoverTrigger.All) =>
        ComboHandoverState.Write(nameof(ClearDefault), null, null, triggers, Assembly.GetCallingAssembly());

    /// <summary>The effective default factor for a single trigger bucket (every mod's default multiplied; <c>1.0</c> when none).
    /// Readable on any side, any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double GetDefault(ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.GetDefault(trigger);

    /// <summary>Sets this mod's factor for one player; overrides this mod's default for that player. Server or host only,
    /// tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is negative, NaN or infinite, or
    /// <paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity (1 to 1023).</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Set(EntityId player, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) =>
        ComboHandoverState.Write(nameof(Set), player, factor, triggers, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's values for one player and <paramref name="triggers"/> (player, category and defaults restored).
    /// Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Clear(EntityId player, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) =>
        ComboHandoverState.ClearPlayer(player, triggers, Assembly.GetCallingAssembly());

    /// <summary>The effective player-layer factor for one player and single trigger bucket (every mod's value multiplied;
    /// <c>1.0</c> when none). Readable on any side, any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double Get(EntityId player, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.Get(player, trigger);

    /// <summary>Sets this mod's default factor for one weapon category for every player. Multiplies the player factor for
    /// weapons of that category. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is negative, NaN or infinite, or
    /// <paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="ArgumentException"><paramref name="category"/> has no name.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetCategoryDefault(WeaponCategory category, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) =>
        ComboHandoverState.WriteClass(nameof(SetCategoryDefault), category, null, factor, triggers, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's default factor for one weapon category. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="category"/> has no name.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearCategoryDefault(WeaponCategory category, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) =>
        ComboHandoverState.WriteClass(nameof(ClearCategoryDefault), category, null, null, triggers, Assembly.GetCallingAssembly());

    /// <summary>The effective default factor of one weapon category for a single trigger bucket (<c>1.0</c> when none).
    /// Readable on any side, any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double GetCategoryDefault(WeaponCategory category, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.GetCategoryDefault(category, trigger);

    /// <summary>Sets this mod's factor for one player and one weapon category. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is negative, NaN or infinite, or
    /// <paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity or <paramref name="category"/> has no name.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetCategory(EntityId player, WeaponCategory category, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) =>
        ComboHandoverState.WriteClass(nameof(SetCategory), category, player, factor, triggers, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's factor for one player and one weapon category. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="category"/> has no name.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearCategory(EntityId player, WeaponCategory category, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) =>
        ComboHandoverState.WriteClass(nameof(ClearCategory), category, player, null, triggers, Assembly.GetCallingAssembly());

    /// <summary>The effective weapon-category factor for one player and single trigger bucket (<c>1.0</c> when none).
    /// Readable on any side, any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double GetCategory(EntityId player, WeaponCategory category, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.GetCategory(player, category, trigger);

    /// <summary>Sets this mod's factor for one item for every player. Multiplies the player and weapon-category layers.
    /// Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is negative, NaN or infinite, or
    /// <paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="ArgumentException"><paramref name="item"/> is <see cref="ItemId.None"/>.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetItem(ItemId item, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) =>
        ComboHandoverState.WriteItem(nameof(SetItem), item, factor, triggers, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's factor for one item. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="item"/> is <see cref="ItemId.None"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="triggers"/> is empty or has unknown bits.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearItem(ItemId item, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) =>
        ComboHandoverState.WriteItem(nameof(ClearItem), item, null, triggers, Assembly.GetCallingAssembly());

    /// <summary>The effective item-layer factor for one item and single trigger bucket (<c>1.0</c> when none).
    /// Readable on any side, any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double GetItem(ItemId item, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.GetItem(item, trigger);

    /// <summary>The effective factor applied to a combo hand-over of <paramref name="trigger"/> with a weapon of
    /// <paramref name="category"/>: player factor times category factor. Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double GetEffective(EntityId player, WeaponCategory category, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.GetEffective(player, category, trigger);

    /// <summary>The effective factor applied to a combo hand-over of <paramref name="trigger"/> with <paramref name="item"/>:
    /// player factor times the item's weapon-category factor (<see cref="ActionSpeed.WeaponCategoryOf"/>) times the item factor.
    /// Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="trigger"/> is not a single trigger bit.</exception>
    [AnyThread]
    public static double GetEffectiveForItem(EntityId player, ItemId item, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) =>
        ComboHandoverState.GetEffectiveForItem(player, item, trigger);

    /// <summary>An effective player-layer combo hand-over factor changed (any side).</summary>
    /// <remarks>Raised on the thread that changed it: the server's tick thread, or a joined client's main thread when the
    /// server's factors arrive. A handler goes when its mod unloads.</remarks>
    public static event Action<ComboHandoverChanged>? Changed
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add => ComboHandoverState.AddHandler(value, Assembly.GetCallingAssembly());
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        remove => ComboHandoverState.RemoveHandler(value, Assembly.GetCallingAssembly());
    }
}
