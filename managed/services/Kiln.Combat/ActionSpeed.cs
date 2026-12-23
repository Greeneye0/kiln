// SPDX-License-Identifier: MIT
// Kiln.ActionSpeed (Kiln 0.2.0-dev.31.30, mod API 0.2.28): per-player speed of melee, bow, tool (and since 0.2.0-dev.32.37
// staff and wand) actions. The public
// surface is the one settled for the Combat And Attack Tweaks author (docs/kiln/services/combat.md, "Action speed");
// the state, the native table and the kiln:speed relay are ActionSpeedState.cs, ActionSpeedNative.cs and
// ActionSpeedRelay.cs.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

// ActionKind moved to Kiln.Api in 0.2.0-dev.31.30 (Kiln.Client needs it too); mods built against the preview SDK, where
// it sat in Kiln.Combat, still find it through this forward.
[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Kiln.ActionKind))]

namespace Kiln;

/// <summary>An effective action speed changed (<see cref="ActionSpeed.Changed"/>).</summary>
/// <param name="Player">The player whose value changed.</param>
/// <param name="Kind">The action kind.</param>
/// <param name="Multiplier">The new effective multiplier (every mod's value multiplied, clamped).</param>
public readonly record struct ActionSpeedChanged(EntityId Player, ActionKind Kind, double Multiplier);

/// <summary>Which parts of <see cref="ActionSpeed"/> work in this game. Each false part has its reason in
/// <see cref="Reason"/> (capabilities <c>combat.action_speed</c>, <c>combat.bow_timing</c>, <c>combat.melee_sampling</c>,
/// <c>combat.action_speed.prediction</c>).</summary>
/// <param name="Sequence">The action sequence clock is scaled (hit events, combos, recovery).</param>
/// <param name="Graph">The animation graph delta is scaled (visible and collision poses).</param>
/// <param name="BowTiming">Bow charge and fire durations are scaled (staffs and wands: <see cref="CastTiming"/>).</param>
/// <param name="MeleeSampling">Melee contacts are sampled between frames above <see cref="ActionSpeed.MeleeSamplingAbove"/>.</param>
/// <param name="Prediction">A joined client applies the rates to its own actor's prediction and presentation.</param>
/// <param name="Reason">Why a part is off, or null.</param>
public sealed record ActionSpeedStatus(bool Sequence, bool Graph, bool BowTiming, bool MeleeSampling, bool Prediction,
                                       string? Reason)
{
    /// <summary>Staff and wand charge and fire durations are scaled (<see cref="ActionKind.Staff"/>,
    /// <see cref="ActionKind.Wand"/>; capability <c>combat.bow_timing</c>, the same site as bows). False with the reason in
    /// <see cref="Reason"/> on a build whose reflection does not name the game's Staff and Wand weapon types, or with an
    /// older kiln-combat.dll. Since 0.2.0-dev.32.37.</summary>
    public bool CastTiming { get; init; }

    /// <summary>The game's weapon classes are known here, so class layers apply (<see cref="ActionSpeed.WeaponCategories"/>;
    /// since 0.2.0-dev.32.9). False before the item catalog was read (or, on a joined client, before the server's list
    /// arrived), or with the reason in <see cref="Reason"/> when the game's data could not be read.</summary>
    public bool WeaponCategories { get; init; }
}

/// <summary>Per-player speed multipliers for melee, bow, tool, staff and wand actions. Kiln scales the action sequence clock
/// and the animation graph delta together, divides a bow's, a staff's and a wand's fresh, skill-adjusted charge and fire
/// durations, samples melee contacts
/// between frames above <see cref="MeleeSamplingAbove"/> (the game's own box colliders; contacts go into the original impact
/// before damage, so block and repeat-hit rules apply), and sends the effective rates to joined clients itself.
/// Each mod's values are its own; across mods they multiply, clamped to [<see cref="Min"/>, <see cref="Max"/>]; a mod's
/// values go when it unloads. At 1.0 everywhere nothing is scaled. Players only.</summary>
/// <remarks>
/// <para>Since Kiln 0.2.0-dev.31.30 (mod API 0.2.28). Kiln provides the mechanism; which multipliers to use is the mod's
/// choice, and nothing changes in a game until a mod sets a value.</para>
/// <para>Since 0.2.0-dev.32.9 (mod API 0.2.37) a mod can also set a multiplier per weapon category
/// (<see cref="SetCategory"/>, <see cref="SetCategoryDefault"/>, <see cref="GetEffective"/>) and read what the game's own
/// speed skills do to a weapon's combo (<see cref="GameComboSpeedOf"/>).</para>
/// <para>Since 0.2.0-dev.32.37 (mod API 0.2.56) a mod can set a multiplier per item too (<see cref="SetItem"/>,
/// <see cref="GetItem"/>, <see cref="GetEffectiveForItem"/>): per-weapon attack speed. The items registry's
/// <c>attackSpeed</c> field feeds the same layer.</para>
/// <para>What is classified: a player's light and heavy melee attacks and their combos (a melee weapon's Primary and
/// Heavy triggers), tool swings (axes, pickaxes and the other tools, their skill swings included), a bow's draw and
/// shot (while the player's ranged weapon is a bow), and since 0.2.0-dev.32.37 a staff's cast and a wand's shot at their
/// own kinds (<see cref="ActionKind.Staff"/>, <see cref="ActionKind.Wand"/>). Blocks, dodges, a weapon's special, eating
/// and everything else keep the game's timing.</para>
/// <para>Staffs and wands (since 0.2.0-dev.32.37): the multiplier divides the charge and fire durations the game built for
/// the cast, after its own attributes (a staff: the longer of the staff's and the spell's times times
/// RangedCombat_Spell_ChargeDurationMod and _FireDurationMod, which Quick Charge lowers; a wand: its own 0.25 s charge and
/// 0.416 s fire time, which no attribute changes; the wand's hold attack: its 1.5 s fire time), and scales the cast and
/// shot animations like a bow's. A cast already charging keeps the durations it started with. Kiln clients predict it
/// with the server's values; a vanilla client or an older Kiln predicts the game's timing and the server's result
/// counts. A mod's "haste" is one line: <c>ActionSpeed.Set(player, ActionKind.Staff, 1 + haste)</c> (and the same for
/// <see cref="ActionKind.Wand"/>).</para>
/// <para>Melee sampling (since 0.2.0-dev.31.31): while a player's effective melee multiplier is above
/// <see cref="MeleeSamplingAbove"/>, the authority casts the game's own box collider of the swing at up to ten poses between
/// two server frames and hands what it touches to the original impact before damage. A server admin can switch it off
/// with <c>kiln/config/combat.json</c> <c>{"meleeSampling": false}</c>; <see cref="ActionSpeedStatus.MeleeSampling"/> then
/// says false and <see cref="ActionSpeedStatus.Reason"/> says why.</para>
/// <para>Where it applies: the server world (a dedicated server or a host) for every player; a joined client with Kiln
/// applies the server's rates to its own player's prediction and presentation (other players look as the server sends
/// them). A client on an older Kiln sees server-timed results.</para>
/// </remarks>
/// <example><code>
/// public override void OnLoad()
/// {
///     if (!ActionSpeed.Available) { Log.Warn($"action speed: {ActionSpeed.Status.Reason}"); return; }
///     if (Client.IsRemote) return;                 // the host or the server decides
///     ActionSpeed.SetDefault(ActionKind.Melee, 2.0); // every player, also later joins
///     ActionSpeed.SetDefault(ActionKind.Bow, 1.5);
/// }
///
/// // a mod attribute "haste" (0.25 = 25 % faster casting) on staffs and wands
/// void ApplyHaste(EntityId player, double haste)
/// {
///     ActionSpeed.Set(player, ActionKind.Staff, 1 + haste);
///     ActionSpeed.Set(player, ActionKind.Wand, 1 + haste);
/// }
/// </code></example>
/// <remarks>Since 1.0, a call from a mod that has unloaded sets and clears nothing, and a handler it adds to
/// <see cref="ActionSpeed.Changed"/> is not kept.</remarks>
public static class ActionSpeed
{
    /// <summary>The smallest effective multiplier.</summary>
    public const double Min = 0.5;

    /// <summary>The largest effective multiplier.</summary>
    public const double Max = 10.0;

    /// <summary>Kiln samples melee contacts between frames while a player's effective melee multiplier is above this.</summary>
    public const double MeleeSamplingAbove = 2.0;

    /// <summary>The sequence and graph scaling work in this game (server, host or joined client).</summary>
    [AnyThread]
    public static bool Available => ActionSpeedState.Available;

    /// <summary>Which parts work here, with the reason for any that don't.</summary>
    [AnyThread]
    public static ActionSpeedStatus Status => ActionSpeedState.ReadStatus();

    /// <summary>Sets this mod's multiplier for <paramref name="kind"/> for every player, now and later joins.
    /// Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is outside [<see cref="Min"/>,
    /// <see cref="Max"/>], NaN or infinite.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetDefault(ActionKind kind, double multiplier) =>
        ActionSpeedState.Write(nameof(SetDefault), kind, null, multiplier, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's default for <paramref name="kind"/>. Server or host only, tick thread.</summary>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearDefault(ActionKind kind) => ActionSpeedState.Write(nameof(ClearDefault), kind, null, null, Assembly.GetCallingAssembly());

    /// <summary>The effective default multiplier of <paramref name="kind"/>: what <see cref="SetDefault"/> set, every mod's
    /// default multiplied and clamped to [<see cref="Min"/>, <see cref="Max"/>]; 1.0 when no mod set one. A player with a
    /// value of their own (<see cref="Set"/>) runs at <see cref="Get"/> instead. Readable on any side.</summary>
    /// <remarks>On a joined client it is the value the server sent (1.0 before it did). Any thread. Since
    /// 0.2.0-dev.33.23.</remarks>
    [AnyThread]
    public static double GetDefault(ActionKind kind) => ActionSpeedState.GetDefault(kind);

    /// <summary>Sets this mod's multiplier for one player; it overrides this mod's default for that player.
    /// Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is outside [<see cref="Min"/>,
    /// <see cref="Max"/>], NaN or infinite.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity (1 to 1023).</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Set(EntityId player, ActionKind kind, double multiplier) =>
        ActionSpeedState.Write(nameof(Set), kind, player, multiplier, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's value for one player and kind (its default applies again).</summary>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Clear(EntityId player, ActionKind kind) => ActionSpeedState.Write(nameof(Clear), kind, player, null, Assembly.GetCallingAssembly());

    /// <summary>Removes all of this mod's values for one player.</summary>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Clear(EntityId player) => ActionSpeedState.ClearPlayer(player, Assembly.GetCallingAssembly());

    /// <summary>The effective multiplier: every mod's value multiplied, clamped to [<see cref="Min"/>, <see cref="Max"/>].
    /// Readable on any side.</summary>
    /// <remarks>On a joined client it is the value the server sent (1.0 before it did, or from a server without it).
    /// Any thread.</remarks>
    [AnyThread]
    public static double Get(EntityId player, ActionKind kind) => ActionSpeedState.Get(player, kind);

    // ---- weapon classes (since 0.2.0-dev.32.9, kiln#172). Names of their own, not overloads of the kinds' methods: the API
    // is additive in source (docs/kiln/modding/contract.md, "Additive in source") ----

    /// <summary>The game's weapon classes known here, in the game's order: read from the game's data with the item catalog
    /// (a server or host), or the server's list on a joined client. Empty until then.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.9. The classes are the game's own (one per weapon category of the item registry);
    /// Kiln has no list of them. Any thread.</remarks>
    [AnyThread]
    public static IReadOnlyList<WeaponCategory> WeaponCategories => ActionSpeedClasses.All.Select(c => new WeaponCategory(c.Name)).ToArray();

    /// <summary>The weapon class of an item (its weapon category in the game's data), or null when it has none or the classes
    /// are not known here yet. Any thread.</summary>
    /// <param name="item">The item.</param>
    [AnyThread]
    public static WeaponCategory? WeaponCategoryOf(ItemId item) =>
        ActionSpeedClasses.ClassOf(item.Value) is var id and > 0 && ActionSpeedClasses.ById(id) is { } c ? new WeaponCategory(c.Name) : null;

    /// <summary>Sets this mod's multiplier for one weapon class for every player, now and later joins. It multiplies the
    /// action kind's multiplier for the actions of items of that class (a greatsword's swings at Melee times GreatSword).
    /// Server or host only, tick thread.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.9. A class can be set before the game's classes are known (in <c>OnLoad</c>); it applies
    /// once they are. A name the game does not have changes nothing, and Kiln's log says so once.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is outside [<see cref="Min"/>,
    /// <see cref="Max"/>], NaN or infinite.</exception>
    /// <exception cref="ArgumentException"><paramref name="category"/> has no name.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetCategoryDefault(WeaponCategory category, double multiplier) =>
        ActionSpeedState.WriteClass(nameof(SetCategoryDefault), category, null, multiplier, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's default for one weapon class. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="category"/> has no name.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearCategoryDefault(WeaponCategory category) =>
        ActionSpeedState.WriteClass(nameof(ClearCategoryDefault), category, null, null, Assembly.GetCallingAssembly());

    /// <summary>The effective default multiplier of one weapon class: what <see cref="SetCategoryDefault"/> set, every mod's
    /// default of that class multiplied and clamped; 1.0 for a class nobody set (or a category with no name). A player with
    /// a value of their own (<see cref="SetCategory"/>) runs at <see cref="GetCategory"/> instead. Readable on any side (a
    /// joined client: the server's).</summary>
    /// <remarks>Any thread. Since 0.2.0-dev.33.23.</remarks>
    [AnyThread]
    public static double GetCategoryDefault(WeaponCategory category) => ActionSpeedState.GetDefault(category);

    /// <summary>Sets this mod's multiplier for one weapon class and one player; it overrides this mod's default of that class
    /// for that player. Server or host only, tick thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is outside [<see cref="Min"/>,
    /// <see cref="Max"/>], NaN or infinite.</exception>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity (1 to 1023), or
    /// <paramref name="category"/> has no name.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetCategory(EntityId player, WeaponCategory category, double multiplier) =>
        ActionSpeedState.WriteClass(nameof(SetCategory), category, player, multiplier, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's value for one player and weapon class (its default of that class applies again).</summary>
    /// <exception cref="ArgumentException"><paramref name="category"/> has no name.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearCategory(EntityId player, WeaponCategory category) =>
        ActionSpeedState.WriteClass(nameof(ClearCategory), category, player, null, Assembly.GetCallingAssembly());

    /// <summary>The effective multiplier of one weapon class for a player: every mod's value multiplied, clamped. 1.0 for a
    /// class nobody set. Readable on any side (a joined client: the server's).</summary>
    [AnyThread]
    public static double GetCategory(EntityId player, WeaponCategory category) => ActionSpeedState.Get(player, category);

    /// <summary>The multiplier an action of <paramref name="kind"/> with an item of <paramref name="category"/> runs at:
    /// the kind's effective multiplier times the class's, clamped to [<see cref="Min"/>, <see cref="Max"/>]. Any thread.</summary>
    [AnyThread]
    public static double GetEffective(EntityId player, ActionKind kind, WeaponCategory category) => ActionSpeedState.Get(player, kind, category);

    // ---- item factors (since 0.2.0-dev.32.37). Names of their own, not overloads (docs/kiln/modding/contract.md, "Additive
    // in source") ----

    /// <summary>Sets this mod's multiplier for one item for every player, now and later joins. It multiplies the action
    /// kind's and the weapon class's multipliers for every classified action that uses the item (a greatsword's swings at
    /// Melee x GreatSword x the item), clamped to [<see cref="Min"/>, <see cref="Max"/>]. Server or host only, tick
    /// thread.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.37 (mod API 0.2.56). Across mods the item's values multiply, and with the items
    /// registry's <c>attackSpeed</c> factor. This changes the timing only: the item's "Attack Speed" tooltip row stays as
    /// it is (the items registry's <c>attackSpeed</c> field writes that row). A mod's values go when it unloads.</remarks>
    /// <param name="item">The item (melee weapon, tool or bow).</param>
    /// <param name="multiplier">This mod's factor, <see cref="Min"/> to <see cref="Max"/>; 1.0 is the game's timing.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="multiplier"/> is outside [<see cref="Min"/>,
    /// <see cref="Max"/>], NaN or infinite.</exception>
    /// <exception cref="ArgumentException"><paramref name="item"/> is <see cref="ItemId.None"/>.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void SetItem(ItemId item, double multiplier) => ActionSpeedState.WriteItem(nameof(SetItem), item, multiplier, Assembly.GetCallingAssembly());

    /// <summary>Removes this mod's multiplier for one item. Server or host only, tick thread.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.37 (mod API 0.2.56).</remarks>
    /// <param name="item">The item.</param>
    /// <exception cref="ArgumentException"><paramref name="item"/> is <see cref="ItemId.None"/>.</exception>
    /// <exception cref="InvalidOperationException">Called on a joined client.</exception>
    [TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearItem(ItemId item) => ActionSpeedState.WriteItem(nameof(ClearItem), item, null, Assembly.GetCallingAssembly());

    /// <summary>The effective factor of one item: every mod's value and the items registry's <c>attackSpeed</c> factor
    /// multiplied, clamped to [<see cref="Min"/>, <see cref="Max"/>]; 1.0 when none. Readable on any side (a joined client:
    /// the server's). Any thread.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.37 (mod API 0.2.56). A change of the registry's factor shows here from Kiln's next
    /// service tick.</remarks>
    /// <param name="item">The item.</param>
    [AnyThread]
    public static double GetItem(ItemId item) => ActionSpeedState.GetItem(item);

    /// <summary>The multiplier an action of <paramref name="kind"/> with <paramref name="item"/> runs at for a player: the
    /// kind's effective multiplier times the item's weapon class's (<see cref="WeaponCategoryOf"/>) times the item's
    /// (<see cref="GetItem"/>), clamped to [<see cref="Min"/>, <see cref="Max"/>]. Any thread.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.37 (mod API 0.2.56). Only actions Kiln classifies are scaled (see
    /// <see cref="ActionSpeed"/>): a block with a sword keeps the game's timing whatever this says.</remarks>
    /// <param name="player">The player.</param>
    /// <param name="kind">The action kind.</param>
    /// <param name="item">The used item.</param>
    [AnyThread]
    public static double GetEffectiveForItem(EntityId player, ActionKind kind, ItemId item) =>
        ActionSpeedState.GetForItem(player, kind, item);

    // ---- the game's own combo speed (since 0.2.0-dev.32.9, kiln#172) ----

    /// <summary>How much the player's unlocked skill nodes speed up <paramref name="weapon"/>'s light-attack combo in the
    /// game's own data (Heavy Hitter on a greatsword: 1.1098), or null when the item has no light-attack combo or the read is
    /// not available here (<see cref="ActionSpeedStatus.Reason"/>). A mod that copies a game speed skill can show the
    /// game's number and skip its own multiplier where the player has the original node. Server or host, tick thread.</summary>
    /// <remarks>Since Kiln 0.2.0-dev.32.9. The game's speed skills are earlier combo hand-overs in the weapon's sequences, not
    /// a factor: this follows the combo as the game plays it with the attack held (docs/kiln/services/combat.md, "The game's
    /// own speed skills").</remarks>
    /// <param name="player">The player (its unlocked nodes: <c>Progression.UnlockedNodes</c>).</param>
    /// <param name="weapon">The weapon.</param>
    /// <exception cref="ArgumentException"><paramref name="player"/> is not a player entity.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public static GameComboSpeed? GameComboSpeedOf(EntityId player, ItemId weapon) => ActionSpeedCombo.Of(player, weapon);

    /// <summary>The same for any set of skill nodes (skill node ids, unlocked or not): what those nodes would do to the
    /// weapon's combo. At most 1,024 distinct non-zero ids are used. Tick thread.</summary>
    /// <param name="weapon">The weapon.</param>
    /// <param name="skillNodes">Skill node ids taken as unlocked; none: the default combo (factor 1).</param>
    /// <exception cref="ArgumentNullException"><paramref name="skillNodes"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    public static GameComboSpeed? GameComboSpeedWith(ItemId weapon, IEnumerable<uint> skillNodes) =>
        ActionSpeedCombo.With(weapon, skillNodes);

    /// <summary>An effective value changed (any side).</summary>
    /// <remarks>Raised on the thread that changed it: the server's tick thread, or a joined client's main thread when the
    /// server's rates arrive. A handler goes when its mod unloads.</remarks>
    public static event Action<ActionSpeedChanged>? Changed
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        add => ActionSpeedState.AddHandler(value, Assembly.GetCallingAssembly());
        remove => ActionSpeedState.RemoveHandler(value);
    }
}
