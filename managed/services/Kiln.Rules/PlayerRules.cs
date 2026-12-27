// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>How far a player collects (<see cref="PlayerRules.LootReach"/>), in metres above 0; a null number is the game's.
/// Any distance is taken as asked. Above 50 metres, the farthest Auto Loot offers its players, a line in the log says so: every
/// step searches that much of the world. Since 1.0.</summary>
/// <param name="Loose">Items lying loose: the pickup radius of the game's own loot pass.</param>
/// <param name="Corpses">Corpses of creatures: Kiln collects them by itself within this distance.</param>
/// <param name="Chests">Chests with the world's loot: Kiln opens and collects them by itself within this distance.</param>
/// <param name="Plants">Ripe wild plants: Kiln gathers them by itself within this distance.</param>
public sealed record LootReachRule(double? Loose = null, double? Corpses = null, double? Chests = null, double? Plants = null)
{
    // Greeneye0's Auto Loot, where the methods come from, goes up to 50 metres: beyond that nobody has tried them
    internal const double TriedMetres = 50;

    internal IEnumerable<(string Name, double? Metres)> Each() =>
        [("loose", Loose), ("corpses", Corpses), ("chests", Chests), ("plants", Plants)];

    /// <summary>Whether Kiln collects anything by itself (corpses, chests or plants).</summary>
    internal bool Collects => Corpses is not null || Chests is not null || Plants is not null;
}

/// <summary>
/// What a rule set asks of the game for the players it applies to. Every member is optional: null means "no opinion",
/// and the game's own rule stands unless another rule set says otherwise. Several rule sets can apply to one player at
/// once (from several mods, scopes and times); <see cref="Rules"/> combines them member by member:
/// <list type="bullet">
/// <item>switches (<c>bool?</c>): <c>true</c> from any rule set grants it, an explicit <c>false</c> from any rule set
/// denies it, and a denial wins. The server's <c>kiln/config/rules.json</c> can deny any switch for everyone;</item>
/// <item>multipliers (<see cref="BuildCost"/>, <see cref="BuildRefund"/>, <see cref="DigDamage"/>, <see cref="GlideSink"/>,
/// <see cref="FallSpeed"/>, and the tool radii <see cref="DigRadius"/>, <see cref="RakeRadius"/>, <see cref="OvergrowthRadius"/>,
/// <see cref="DecayRadius"/>): multiplied together, then held to the server's limits;</item>
/// <item>floors (<see cref="MinHealth"/>, <see cref="MinStamina"/>, <see cref="MinMana"/>, <see cref="MinShroudTime"/>): the
/// highest wins;</item>
/// <item><see cref="Water"/>: the most generous wins (the fastest rate; the items of every rule set).</item>
/// <item><see cref="GlideBoost"/>, <see cref="GlideSteer"/>, <see cref="GlideTurn"/>: the most generous wins (each value separately).</item>
/// <item><see cref="CharacterFlight"/>: an explicit <see cref="CharacterFlightMode.Off"/> wins, then the widest mode.</item>
/// <item><see cref="FlightPose"/>, <see cref="FlightVerticalSpeed"/>, <see cref="FlightVerticalSprintFactor"/>: the rule set
/// set last that names one wins.</item>
/// <item><see cref="AirJumps"/>, <see cref="AirJumpSpeed"/>, <see cref="UpdraftsPerFlight"/>: the largest wins (since 1.0).</item>
/// <item><see cref="SkillCost"/>: the smallest wins (the server's <c>minSkillCost</c> is its floor).</item>
/// <item>Player view distances: the smallest explicitly set value wins; unset contributes nothing.</item>
/// <item><see cref="NoClip"/>: a switch like the others (an explicit false wins), and each rule set's request is used up
/// by a death or a teleport of the player (see the member).</item>
/// </list>
/// The same object reads from and writes to JSON (camelCase): a preset in <c>kiln/config/rules/&lt;name&gt;.json</c> is
/// one of these.
/// </summary>
public sealed record PlayerRules
{
    internal const ActiveAltarPlacementRules KnownActiveAltarPlacementRules = ActiveAltarPlacementRules.RequireFullCoverage |
        ActiveAltarPlacementRules.IgnoreNoBuildZones | ActiveAltarPlacementRules.BuildInShroud |
        ActiveAltarPlacementRules.IgnoreEnemiesNearby | ActiveAltarPlacementRules.IgnoreTooFarAway |
        ActiveAltarPlacementRules.IgnoreAreaOccupied | ActiveAltarPlacementRules.IgnoreSurfaceAngle |
        ActiveAltarPlacementRules.IgnoreTerrainMaterial | ActiveAltarPlacementRules.BuildInWater |
        ActiveAltarPlacementRules.IgnoreWaterSourceLimit | ActiveAltarPlacementRules.IgnoreTameAnimalLimit;

    // ---- movement ----

    /// <summary>The game's building fly mode outside bases too (the game allows it only inside a base, for players with
    /// the building permission and the fly-mode unlock; with this none of those is needed). Needs Kiln in the player's
    /// game.</summary>
    public bool? FlyAnywhere { get; init; }

    /// <summary>The character goes where the player flew: when the flight ends (the fly key, a hit, or the rule ending
    /// outside a base) Kiln puts it on the ground below the spark, invulnerable until it stands there. (The game leaves it
    /// sitting where the flight began.) Default: on wherever <see cref="FlyAnywhere"/> is on.</summary>
    public bool? FlightCarriesBody { get; init; }

    // ---- placement (the build cursor's refusals; needs Kiln in the player's game) ----

    /// <summary>Build outside bases (the game's "outside a building zone").</summary>
    public bool? BuildOutsideBases { get; init; }

    /// <summary>Build inside the game's no-build zones (around points of interest, dungeons, altars).</summary>
    public bool? IgnoreNoBuildZones { get; init; }

    /// <summary>Build with enemies nearby.</summary>
    public bool? IgnoreEnemiesNearby { get; init; }

    /// <summary>Build inside the Shroud.</summary>
    public bool? BuildInShroud { get; init; }

    /// <summary>Build in other players' bases without their permission. Off unless the server's rules.json allows it.</summary>
    public bool? IgnoreBasePermissions { get; init; }

    /// <summary>Build farther away than the game's reach (the cursor's "too far"). Since 0.2.0-dev.32.2.</summary>
    public bool? IgnoreTooFarAway { get; init; }

    /// <summary>Place where something already is: blocks and props go into terrain, other blocks and props (the cursor's "not
    /// enough free space"). Since 0.2.0-dev.32.2.</summary>
    public bool? IgnoreAreaOccupied { get; init; }

    /// <summary>Place on surfaces of any angle (the cursor's "surface angle not suitable"). The player's game reports this
    /// one: a game without Kiln still shows it, and the server's answer follows the rule. Since 0.2.0-dev.32.2.</summary>
    public bool? IgnoreSurfaceAngle { get; init; }

    /// <summary>Place on any terrain material (the cursor's "terrain material unsuited"). Since 0.2.0-dev.32.2.</summary>
    public bool? IgnoreTerrainMaterial { get; init; }

    /// <summary>Build in water (the cursor's "cannot be placed in water"). Since 0.2.0-dev.32.2.</summary>
    public bool? BuildInWater { get; init; }

    /// <summary>Rules for ordinary object and hammer placements whose entire bounds fit in one active Flame Altar's area.
    /// A request for <see cref="ActiveAltarPlacementRules.None"/> overrides other active requests for this member.</summary>
    public ActiveAltarPlacementRules? ActiveAltarPlacement { get; init; }

    /// <summary>Permit the game's pickup or dismantle check to ignore a build inhibitor for an ordinary target
    /// inside an active Flame Altar's area. The game's other checks still apply.</summary>
    public bool? IgnoreActiveAltarRemovalInhibitors { get; init; }

    /// <summary>Keep what the player builds outside bases in the save (the game saves terrain only inside bases): Kiln
    /// adds those places to its kept regions (Kiln.Build). Default: on wherever <see cref="BuildOutsideBases"/> is.</summary>
    public bool? KeepBuildsOutsideBases { get; init; }

    // ---- fast travel (since 1.0) ----

    /// <summary>The game's fast travel (the map's, an altar's) may start in the Shroud. The four travel rules are about a
    /// player on foot: for one seated on a creature the game's own answer stays. The server decides; the player's map
    /// needs Kiln in their game to offer it too. They do not apply to <see cref="Teleport.To"/>, which never asks.
    /// Effective rules deny it where rules.json sets <c>allowTravelFromShroud</c> false (<c>travelFromShroud</c>) or this
    /// build has no travel hook (<c>travelUnavailable</c>). Since 1.0.</summary>
    public bool? TravelFromShroud { get; init; }

    /// <summary>The game's fast travel may start while the player is falling; as <see cref="TravelFromShroud"/>
    /// (<c>allowTravelWhileFalling</c>). Since 1.0.</summary>
    public bool? TravelWhileFalling { get; init; }

    /// <summary>The game's fast travel may start while the glider is open; as <see cref="TravelFromShroud"/>
    /// (<c>allowTravelWhileGliding</c>; <c>travelWhileGlidingUnavailable</c> where this build has no hook for a travel
    /// that starts while another action runs). The glide goes on while the travel is cast. Since 1.0.</summary>
    public bool? TravelWhileGliding { get; init; }

    /// <summary>The game's fast travel may start under water; as <see cref="TravelFromShroud"/>
    /// (<c>allowTravelUnderWater</c>). Since 1.0.</summary>
    public bool? TravelUnderWater { get; init; }

    /// <summary>The game's own fast travels (the map's, an altar's) move this player only once the destination is loaded
    /// on the server, so that they are never put into unloaded ground. After 10 s without that the player stays where
    /// they are. The server's alone: it works for a player without Kiln too. Only a travel the player started waits, never
    /// the respawn after a death or the game bringing somebody back into the world. Not for a player seated on a creature,
    /// and not for <see cref="Teleport.To"/>, which asks with <see cref="TeleportOptions.WaitForGround"/>. Effective rules
    /// deny it where this build has no hook for it (<c>travelWaitForGroundUnavailable</c>;
    /// <see cref="Teleport.CanWaitForGround"/> and <see cref="Teleport.CanCast"/>). Since 1.0.</summary>
    public bool? TravelWaitForGround { get; init; }

    // ---- costs ----

    /// <summary>x what placing blocks, terrain and props takes from the inventory (0 = free; free also lifts the
    /// cursor's "missing materials").</summary>
    public double? BuildCost { get; init; }

    /// <summary>x what dismantling and undo give back. Pair a low <see cref="BuildCost"/> with a low refund, or placing
    /// and dismantling turns into a material source.</summary>
    public double? BuildRefund { get; init; }

    /// <summary>Requests crafting without input costs: a craft from a crafting menu (the inventory, a crafting station, an NPC
    /// crafter) takes no materials. The recipe's payment answers paid inside the game's own transaction on the server; a Kiln
    /// player's game enables Craft without the materials too. A recipe's water and a production station's cycle still cost.
    /// Effective rules deny it where rules.json sets <c>allowFreeCrafting</c> false (<c>freeCrafting</c>) or this build has no
    /// recipe-payment hook (<c>freeCraftingUnavailable</c>); the game then keeps its own crafting behavior.</summary>
    public bool? FreeCrafting { get; init; }

    /// <summary>Used consumables are not removed: fired arrows, thrown items and staff ammunition, food, drinks,
    /// potions and bandages (kiln.rules' consume hooks; denied where this build has none of them).</summary>
    public bool? KeepConsumables { get; init; }

    // ---- mining ----

    /// <summary>x the damage the player's tools deal to terrain and building blocks (1000 breaks anything breakable in
    /// one hit; unbreakable stays unbreakable).</summary>
    public double? DigDamage { get; init; }

    // ---- tool tuning (since 0.2.0-dev.32.16; kiln.rules' ToolRadius and MineAny hooks; the server's game only) ----

    /// <summary>The largest tool radius factor any rule may give (<see cref="DigRadius"/>, <see cref="RakeRadius"/>,
    /// <see cref="OvergrowthRadius"/>, <see cref="DecayRadius"/>): 4 times the game's radius. Since 0.2.0-dev.32.16.</summary>
    public const double ToolRadiusLimit = 4;

    /// <summary>The smallest tool radius factor any rule may give: a quarter of the game's radius. Since 0.2.0-dev.32.16.</summary>
    public const double ToolRadiusMinimum = 0.25;

    /// <summary>x the radius of the player's digging (the pickaxe and every other tool whose hit removes terrain). The
    /// hit's damage grows with the dug sphere's volume (the factor cubed), so a hit digs the larger sphere about as deep
    /// as the game's digs its own; <see cref="DigDamage"/> still multiplies on top. 1 = the game's. Multiplied with other
    /// rule sets' values, held to <see cref="ToolRadiusMinimum"/>..<see cref="ToolRadiusLimit"/> and the server's
    /// <c>maxToolRadius</c>. A larger hit never reaches where the game's hit at the same point could not: near a base its
    /// point is outside of, or a zone that denies the player terraforming, it runs at the game's size (the same holds for
    /// the other radii). Denied where this server's build has no hook (<c>toolRadiusUnavailable</c>;
    /// <see cref="Rules.ToolRadiusAvailable"/>). Since 0.2.0-dev.32.16.</summary>
    public double? DigRadius { get; init; }

    /// <summary>x the radius of the player's flattening (the rake: the game's Flatten and FlattenHorizontal edits). 1 = the
    /// game's. Combined and held as <see cref="DigRadius"/>. Since 0.2.0-dev.32.16.</summary>
    public double? RakeRadius { get; init; }

    /// <summary>x the radius in which the player's tools add or remove overgrowth (the game's OvergrowthAdd and
    /// OvergrowthRemove edits). 1 = the game's. Combined and held as <see cref="DigRadius"/>. Since 0.2.0-dev.32.16.</summary>
    public double? OvergrowthRadius { get; init; }

    /// <summary>x the radius in which the player's tools add or remove decay (the game's DecayAdd and DecayRemove edits).
    /// 1 = the game's. Combined and held as <see cref="DigRadius"/>. Since 0.2.0-dev.32.16.</summary>
    public double? DecayRadius { get; init; }

    /// <summary>The player's tools break any material: where the game refuses a material for its hardness (an unbreakable
    /// one, or one harder than the tool damages), the hit damages it as the hardest softer material the tool does damage.
    /// Combined as a switch: an explicit false from any rule set wins. Denied where this server's build has no hook
    /// (<c>mineAnyMaterialUnavailable</c>; <see cref="Rules.MineAnyMaterialAvailable"/>) or the server's
    /// <c>allowMineAnyMaterial</c> is false. Since 0.2.0-dev.32.16.</summary>
    public bool? MineAnyMaterial { get; init; }

    // ---- vitals ----

    /// <summary>No damage from hits (Kiln.Combat's invulnerability).</summary>
    public bool? Invulnerable { get; init; }

    /// <summary>No damage from falls, from any height, and no hard-landing stagger (Kiln.Combat's fall event, canceled
    /// on the server). <see cref="Invulnerable"/> already covers falls; this is for rules that keep other damage.</summary>
    public bool? NoFallDamage { get; init; }

    /// <summary>Health is kept at least at this fraction of its max (1 = always full).</summary>
    public double? MinHealth { get; init; }

    /// <summary>Stamina is kept at least at this fraction of its max (1 = never runs out).</summary>
    public double? MinStamina { get; init; }

    /// <summary>Mana is kept at least at this fraction of its max.</summary>
    public double? MinMana { get; init; }

    // ---- the Shroud ----

    /// <summary>The Shroud timer does not go down while the player is in the Shroud, and the Shroud cannot kill them (the
    /// game kills by setting health to 0 when the timer runs out, which <see cref="Invulnerable"/> does not stop). When
    /// the rule ends the timer counts down again from where it stands. A timer already at 0 recovers first.</summary>
    public bool? FreezeShroudTimer { get; init; }

    /// <summary>The Shroud timer never drops below this fraction of its max (1 = always full): below it, it recovers at
    /// the game's own rate (25 s per second); at it, it holds. Also keeps the Shroud from killing the player.</summary>
    public double? MinShroudTime { get; init; }

    // ---- gliding (needs Kiln in the player's game: the glide runs in the game's prediction too) ----

    /// <summary>The glider never forces the player down for a gameplay reason: gliding costs no stamina and does not end
    /// when stamina would have run out. (Landing, a hit, water and letting go still end it, as in the game.)</summary>
    public bool? UnlimitedGliding { get; init; }

    /// <summary>x how fast the glider sinks (1 = the game's; 0 = holds its altitude). Multiplied with other rule sets'
    /// values.</summary>
    public double? GlideSink { get; init; }

    /// <summary>The glider flies like a plane: it climbs and dives where the player looks (climbing costs speed, diving
    /// gives it), and holding the sprint key pushes it along that path, up to a speed cap and a climb rate; letting go
    /// glides on and settles into the game's glide. The most generous of every rule set wins (each value separately).</summary>
    public GlideBoostRule? GlideBoost { get; init; }

    /// <summary>The glider's own nose follows the movement keys: holding S raises it (up to
    /// <see cref="GlideSteerRule.MaxClimbAngle"/> above level), letting go holds the pitch, W dives as in the game. The
    /// game's own glide then follows the real pitch (the model points where it flies), and <see cref="GlideBoost"/> only
    /// speeds the glider up along its nose while sprint is held (no plane path). Applied for a player only when their
    /// game confirmed it steers too (an older Kiln, or a game build without the hook, glides as before, with
    /// <see cref="GlideBoost"/>'s plane path); denied where this server's build has no steering hook. The largest
    /// angle of every rule set wins.</summary>
    public GlideSteerRule? GlideSteer { get; init; }

    /// <summary>How fast this player's glider turns, and whether a Forward held through take-off dives at once, with or
    /// without <see cref="GlideSteer"/>. Only this player's glider is changed (the glider item every player shares is
    /// untouched). Both sides read the same replicated input so the server and the player's prediction agree; applied
    /// per player only once their game confirmed each hook (<see cref="RulesStatus.GlideTurn"/>,
    /// <see cref="RulesStatus.GlideDive"/>). Among rule sets the largest <see cref="GlideTurnRule.Factor"/> and the
    /// largest <see cref="GlideTurnRule.FactorWhileBack"/> win separately, and <see cref="GlideTurnRule.DiveOnHeldForward"/>
    /// is on if any rule set asks. Since 1.0.</summary>
    public GlideTurnRule? GlideTurn { get; init; }

    // ---- the glider and falling (since 0.2.0-dev.32.12; kiln.rules' NoGlider and FallSpeed hooks) ----

    /// <summary>The player cannot open the glider: the game's own check of whether the glider may open (a glider equipped,
    /// in the air) answers "no" each step while the rule is on. A glider already open stays open until it ends as in the
    /// game. The server's answer holds for every player's game; a game without Kiln's hook predicts the glider opening and
    /// is put back (with the hook, kiln:rules, it stays closed on the player's screen too). Combined as a switch: an
    /// explicit false from any rule set wins. Denied where this server's build has no hook (<c>noGliderUnavailable</c>;
    /// <see cref="RulesStatus.NoGlider"/>). Since 0.2.0-dev.32.12.</summary>
    public bool? NoGlider { get; init; }

    /// <summary>The fastest <see cref="FallSpeed"/> any rule may give: 10 times the game's.</summary>
    public const double FallSpeedLimit = 10;

    /// <summary>x how fast the character falls outside a glide (1 = the game's; 0.5 = half as fast, a floaty fall; 0 = it
    /// does not fall at all): the gravity the game picks while the character is not rising, and the top falling speed the
    /// game holds it to, are both scaled, so a jump rises as before and comes down at this speed. A glide's sink stays
    /// <see cref="GlideSink"/>'s. Multiplied with other rule sets' values, held to 0..<see cref="FallSpeedLimit"/>. Fall
    /// damage still follows the game's rule for the fall's height (<see cref="NoFallDamage"/> turns it off). The fall runs
    /// in the player's game too, so it applies to a player only once their game confirmed its fall-speed hook (Kiln's
    /// rules channel); until then that player falls at the game's speed. Denied where this server's build has no hook
    /// (<c>fallSpeedUnavailable</c>; <see cref="RulesStatus.FallSpeed"/>). Since 0.2.0-dev.32.12.</summary>
    public double? FallSpeed { get; init; }

    internal static float CleanFallSpeed(float v) => float.IsFinite(v) && v >= 0 ? Math.Min(v, (float)FallSpeedLimit) : 1f;

    // ---- jumps in the air (since 1.0; kiln.rules' air jump hooks) ----

    /// <summary>How many times the character can jump while in the air, after a jump or after walking off a ledge, with no
    /// double jump skill needed: 1 is one more jump in the air, 0 is none (a learned double jump does nothing), 250 or more
    /// never runs out. <c>null</c> (the default) leaves the game's own double jump. The jump from the ground does not count,
    /// a jump comes 0.2 seconds after the last one at the earliest, and the count starts again on the ground. Where one
    /// key is both the jump and the glider it jumps while a jump is left and opens the glider after the last (250 or more:
    /// never); the glider's own key, or a long press (<c>GameInput.TapOrHold</c>), opens it at any time. Only while
    /// falling: swimming, climbing, mounted, a glide, character flight and NoClip are left alone. Among rule sets the largest wins. The jump
    /// runs in the player's game too, so it applies to a player only once their game confirmed it has the hooks (Kiln's
    /// rules channel); until then that player has the game's own double jump. Denied where this server's build has no hook
    /// (<c>airJumpsUnavailable</c>; <see cref="RulesStatus.AirJumps"/>). See also <c>playerState.airJumpsUsed</c>. Since
    /// 1.0.</summary>
    public int? AirJumps { get; init; }

    /// <summary>The least upward speed, in metres per second, of a jump in the air made while the character is falling, so
    /// that jumping in a long fall still lifts. Jumps that are still rising keep the game's own push. <c>null</c> (the
    /// default) or 0 is the game's own; no upper limit (above 100 the log gets a line). It works with or without <see cref="AirJumps"/>, on the game's own
    /// double jump too. Among rule sets the largest wins. Held back for a player and denied like <see cref="AirJumps"/>.
    /// Since 1.0.</summary>
    public double? AirJumpSpeed { get; init; }

    /// <summary>How many updrafts the glider gives in one flight, from leaving the ground to standing on it again: 1 is the
    /// game's own number, 0 is none, more lets the character climb again. <c>null</c> (the default) leaves the game's one;
    /// no upper limit. One starts at least a second after the last. Each still needs what the game asks of an updraft (the
    /// skill, its cost). The game's own prompt for an updraft goes after the first. Among rule sets the largest wins. The
    /// updraft runs in the player's game too, so it applies to a player only once their game confirmed it has the hooks;
    /// until then that player has the game's one. Denied where this server's build has no hook
    /// (<c>updraftsUnavailable</c>; <see cref="RulesStatus.Updrafts"/>). See also <c>playerState.updraftUsed</c>. Since
    /// 1.0.</summary>
    public int? UpdraftsPerFlight { get; init; }

    /// <summary>The character does not roll on its own when a glide ends on the ground; the landing itself is the game's,
    /// as are its fall damage rules. <c>true</c> takes the roll away,
    /// <c>false</c> says it stays, <c>null</c> (the default) says nothing. Combined as a switch: an explicit false from any
    /// rule set wins. The roll is started in the player's game too, so it applies to a player only once their game
    /// confirmed it has the hooks; until then that player rolls as in the game. Denied where this server's build has no
    /// hook (<c>noLandingRollUnavailable</c>; <see cref="RulesStatus.NoLandingRoll"/>). Since 1.0.</summary>
    public bool? NoLandingRoll { get; init; }

    // ---- loot (since 1.0; kiln.items' loot, server side) ----

    /// <summary>How far this player collects, in metres, with a number each for loose items, corpses, chests and plants; null
    /// numbers are the game's. A <see cref="LootReachRule.Loose"/> number is the reach of the game's own pickup (holding the
    /// loot key, or its auto-collect option). A corpse, chest or plant number makes Kiln collect those by itself within that
    /// distance (the game collects none of them on its own): only loot of the world (never a player's storage, a lost
    /// backpack, a locked chest or a crop), and never anything a quest, a collection or the map counts. What
    /// <see cref="Loot.SetFilter"/> leaves stays behind. Among rule sets the largest of each wins. Works for a player whose
    /// game has no Kiln. Denied where this build cannot do it (<c>lootReachUnavailable</c>, <c>lootCollectUnavailable</c>).
    /// Since 1.0.</summary>
    public LootReachRule? LootReach { get; init; }

    /// <summary>Loose items are picked up at once within the pickup distance instead of flying to the player. Combined as a
    /// switch: an explicit false from any rule set wins. Works for a player whose game has no Kiln (that game may still
    /// show the item flying until the server's pickup arrives). Denied where this build cannot do it
    /// (<c>instantPickupUnavailable</c>). Since 1.0.</summary>
    public bool? InstantPickup { get; init; }

    // ---- character flight (needs Kiln in the player's game: the flight runs in the game's prediction too) ----

    /// <summary>The character itself flies (not the building spark): airborne, it takes off; jump climbs, sneak sinks,
    /// sprint is faster; touching the ground while sinking lands it. <see cref="CharacterFlightMode.BuildingArea"/>
    /// only inside a base's building zone (leaving it in the air ends the flight). Denied where the server's
    /// <c>rules.json</c> sets <c>allowCharacterFlight</c> to false (true by default since 0.2.0-dev.33.27) or the build has
    /// no flight hooks.</summary>
    public CharacterFlightMode? CharacterFlight { get; init; }

    /// <summary>How <see cref="CharacterFlight"/> takes off: <see cref="Kiln.CharacterFlightTakeoff.Jump"/> (any airborne
    /// step, the default) or <see cref="Kiln.CharacterFlightTakeoff.FlightKey"/> (the player turns flight on and off with
    /// Kiln's flight key, so a jump stays a jump; up and down have keys of their own, controller buttons by default).
    /// Null (the usual): the player's own choice, Settings &gt; Kiln &gt; Character flight in their game. An explicit
    /// <see cref="Kiln.CharacterFlightTakeoff.FlightKey"/> in any rule set wins, then an explicit
    /// <see cref="Kiln.CharacterFlightTakeoff.Jump"/>. A player whose game has no Kiln with the flight key (before
    /// 0.2.0-dev.32.37) takes off by jumping. NoClip is not affected. Since 0.2.0-dev.32.37.</summary>
    public CharacterFlightTakeoff? CharacterFlightTakeoff { get; init; }

    /// <summary>How the character looks while it flies (<see cref="CharacterFlight"/>, and <see cref="NoClip"/>'s flight),
    /// from the game's own animations: <see cref="Kiln.FlightPose.Superman"/> (the default: the game's sky-dive body,
    /// banking into sideways movement), <see cref="Kiln.FlightPose.Hover"/> (upright, treading the air, leaning into
    /// sideways movement), <see cref="Kiln.FlightPose.Levitate"/> (relaxed and upright, since 0.2.0-dev.32.38) or
    /// <see cref="Kiln.FlightPose.None"/> (for a mod that animates the flight itself). Actions play their own animations over it
    /// (spell casts, weapon swings, drinking), a ranged weapon in use shows the game's mid-air aim, and a character that
    /// touches the ground stands and walks. Every client sees it, a game without Kiln too (the game replicates the
    /// animation state). Null (the usual): no opinion. When rule sets disagree, the one set last wins. Since
    /// 0.2.0-dev.32.37.</summary>
    public FlightPose? FlightPose { get; init; }

    /// <summary>How fast the character flies up and down, in m/s (<see cref="CharacterFlight"/>, and <see cref="NoClip"/>'s
    /// flight: Kiln's flight is one flight): a held jump climbs and a held sneak sinks at this speed, times
    /// <see cref="FlightVerticalSprintFactor"/> while sprint is held. The horizontal speed stays the game's. Null (the
    /// usual): no opinion, 8 m/s. 0: no vertical movement. Negative, NaN or infinite values are refused
    /// (<see cref="Problems"/>); there is no upper limit. When rule sets disagree, the one set last that names a speed
    /// wins. The climb runs in the flying player's game too, so a player whose game has no Kiln that reads it (before
    /// 0.2.0-dev.33.23) flies at 8 m/s, on the server too. Read back the speed in effect with
    /// <see cref="EffectiveRules.FlightVerticalSpeed"/> (<see cref="Kiln.Rules.Of"/>). It changes nothing while there is no
    /// flight. Since 0.2.0-dev.33.23.</summary>
    public double? FlightVerticalSpeed { get; init; }

    /// <summary>x <see cref="FlightVerticalSpeed"/> while the player holds sprint in Kiln's flight. Null (the usual): no
    /// opinion, 2.5. 1: sprint does not change the vertical speed; 0: no vertical movement while sprint is held. Negative,
    /// NaN or infinite values are refused (<see cref="Problems"/>); there is no upper limit. Combined and delivered as
    /// <see cref="FlightVerticalSpeed"/> (the one set last that names a factor wins); read back the factor in effect with
    /// <see cref="EffectiveRules.FlightVerticalSprintFactor"/>. It changes nothing while there is no flight. Since
    /// 0.2.0-dev.33.23.</summary>
    public double? FlightVerticalSprintFactor { get; init; }

    /// <summary>The character moves through terrain, blocks and props: it flies as with <see cref="CharacterFlight"/>
    /// (at once, from the ground and from water too; jump climbs, sneak sinks, sprint is faster) and the game's
    /// collision step is skipped for it while it does. It needs Kiln in the player's game with the same hook (the
    /// movement is predicted there), and it is off on every server until its <c>rules.json</c> sets
    /// <c>allowNoClip</c>; denied where the build has no collision hook (<see cref="Kiln.NoClip.Available"/>).
    /// <para>A death or a teleport of the player ends it: collision is back, and this rule set's request counts as used
    /// until the set is updated or applied again (<see cref="Kiln.NoClip.Set(EntityId, bool)"/> does that for Kiln's own switch). When it
    /// ends inside something solid, Kiln first puts the character back at the last place where it was free
    /// (<see cref="Kiln.NoClip.Of"/>, <see cref="PlayerNoClipEndedEvent"/>).</para></summary>
    public bool? NoClip { get; init; }

    // ---- water ----

    /// <summary>The player's water containers get water back (Kiln.Items' refill policies).</summary>
    public WaterRule? Water { get; init; }

    // ---- player HUD distances (server-selected per viewer; client-only hooks) ----

    private readonly float? _playerCompassDistance, _playerNameplateDistance, _playerNearDistance;

    /// <summary>Other players' compass marks within this horizontal distance, in metres. Null keeps the game's
    /// 200 m default. The smallest explicitly set value wins across rule sets. Needs Kiln's client hook.
    /// Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside (0, 100000].</exception>
    public float? PlayerCompassDistance
    {
        get => _playerCompassDistance;
        init => _playerCompassDistance = ViewDistance(value, nameof(PlayerCompassDistance));
    }

    /// <summary>Other players' nameplates within this three-axis distance, in metres. Null keeps the game's
    /// 70 m default. Does not change the nameplate fade or inventory-transfer range. The smallest explicitly set
    /// value wins across rule sets. Needs Kiln's client hook. Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside (0, 100000].</exception>
    public float? PlayerNameplateDistance
    {
        get => _playerNameplateDistance;
        init => _playerNameplateDistance = ViewDistance(value, nameof(PlayerNameplateDistance));
    }

    /// <summary>The client UI's near-player flag within this three-axis distance, in metres. Null keeps the game's
    /// 50 m default. Does not change inventory-transfer range. The smallest explicitly set value wins across rule sets.
    /// Needs Kiln's client hooks. Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside (0, 100000].</exception>
    public float? PlayerNearDistance
    {
        get => _playerNearDistance;
        init => _playerNearDistance = ViewDistance(value, nameof(PlayerNearDistance));
    }

    internal static float? CleanViewDistance(float? value) =>
        value is { } v && float.IsFinite(v) && v > 0 && v <= 100000 ? v : null;

    private static float? ViewDistance(float? value, string name) => value is not null && CleanViewDistance(value) is null
        ? throw new ArgumentOutOfRangeException(name, value, "player view distance must be finite and in (0, 100000] metres; null keeps vanilla")
        : value;

    /// <summary>These rules with the compass distance replaced (null clears this request). Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside (0, 100000].</exception>
    public PlayerRules WithPlayerCompassDistance(float? distance) => this with { PlayerCompassDistance = distance };

    /// <summary>These rules with the nameplate distance replaced (null clears this request). Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside (0, 100000].</exception>
    public PlayerRules WithPlayerNameplateDistance(float? distance) => this with { PlayerNameplateDistance = distance };

    /// <summary>These rules with the near-flag distance replaced (null clears this request). Since 0.2.0-dev.32.2.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or is outside (0, 100000].</exception>
    public PlayerRules WithPlayerNearDistance(float? distance) => this with { PlayerNearDistance = distance };

    // ---- skills ----

    private readonly double? _skillCost;

    /// <summary>What unlocking a skill node costs, as a factor of the game's points: 0 = free, 0.5 = half, null = the
    /// game's. Server: the count kiln.skills' PointsSpent hook gives the unlock check, the login budget check and the
    /// respec cost; a Kiln client's skill screen gets it with the other client rules. Merged across rule sets as the
    /// smallest. Range 0..1 (ArgumentOutOfRangeException otherwise). Since mod API 0.2.30.</summary>
    /// <remarks>What a node cost when it was unlocked is kept (per player, saved in <c>kiln/data/kiln-rules</c>): the
    /// points count what was paid, so ending the rule later never leaves a player over budget, and a respec refunds what
    /// was paid, not the game's price. Half rounds the price up (a 1-point node still costs 1). Capabilities
    /// <c>rules.skill_cost</c> (server) and <c>rules.skill_cost.client</c> (a Kiln client's screen and prediction). A
    /// game without Kiln may still show "not enough points" on its skill screen and not send the unlock. Kiln's own
    /// <c>Progression.Unlock</c> without force charges and records the same price (since 0.2.0-dev.32.11; before, the
    /// game's price); a forced one pays the game's price.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 0..1.</exception>
    public double? SkillCost
    {
        get => _skillCost;
        init => _skillCost = value is { } v && (!double.IsFinite(v) || v < 0 || v > 1)
            ? throw new ArgumentOutOfRangeException(nameof(SkillCost), v, "skillCost is a factor 0..1 (0 free, 0.5 half, 1 the game's)")
            : value;
    }

    /// <summary>What <c>/creative</c> requests in addition to the preset where it says nothing. Effective rules still
    /// enforce the server's limits and feature availability; an explicit false in the preset keeps a request off.</summary>
    public static PlayerRules CreativeExtras { get; } = new() { FreeCrafting = true, KeepConsumables = true };

    /// <summary>Kiln's built-in "creative" preset: free flight and building anywhere outside other players' bases,
    /// nothing costs or runs out, tools break blocks in one hit, no damage, a steered glider that never sinks or tires.
    /// The preset itself grants no levels, XP, skill points or unlocks.</summary>
    public static PlayerRules Creative { get; } = new()
    {
        FlyAnywhere = true, FlightCarriesBody = true,
        BuildOutsideBases = true, IgnoreNoBuildZones = true, IgnoreEnemiesNearby = true, BuildInShroud = true,
        KeepBuildsOutsideBases = true, IgnoreActiveAltarRemovalInhibitors = true,
        BuildCost = 0, BuildRefund = 0, DigDamage = 1000,
        Invulnerable = true, MinHealth = 1, MinStamina = 1, MinMana = 1,
        FreezeShroudTimer = true,
        UnlimitedGliding = true, GlideSink = 0, GlideBoost = GlideBoostRule.Default, GlideSteer = GlideSteerRule.Default,
        Water = WaterRule.KeepFull(),
    };

    // ---------------------------------------------------------------------------------------- JSON ----------

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = true,
    };

    /// <summary>Reads rules from JSON (camelCase members, comments allowed). Throws <see cref="JsonException"/> naming
    /// the member that is wrong or unknown.</summary>
    public static PlayerRules FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<PlayerRules>(json, Json) ?? throw new JsonException("empty rules");
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new JsonException($"{(e.ParamName is { } n ? char.ToLowerInvariant(n[0]) + n[1..] : "a member")}: {e.ActualValue} is out of range", e);
        }
    }

    /// <summary>These rules as indented JSON with camelCase members; members that are not set are left out. <see cref="FromJson"/> reads it back.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>These rules with every member <paramref name="other"/> sets taking its place.</summary>
    public PlayerRules With(PlayerRules other) => new()
    {
        FlyAnywhere = other.FlyAnywhere ?? FlyAnywhere, FlightCarriesBody = other.FlightCarriesBody ?? FlightCarriesBody,
        BuildOutsideBases = other.BuildOutsideBases ?? BuildOutsideBases, IgnoreNoBuildZones = other.IgnoreNoBuildZones ?? IgnoreNoBuildZones,
        IgnoreEnemiesNearby = other.IgnoreEnemiesNearby ?? IgnoreEnemiesNearby, BuildInShroud = other.BuildInShroud ?? BuildInShroud,
        IgnoreBasePermissions = other.IgnoreBasePermissions ?? IgnoreBasePermissions,
        IgnoreTooFarAway = other.IgnoreTooFarAway ?? IgnoreTooFarAway, IgnoreAreaOccupied = other.IgnoreAreaOccupied ?? IgnoreAreaOccupied,
        IgnoreSurfaceAngle = other.IgnoreSurfaceAngle ?? IgnoreSurfaceAngle, IgnoreTerrainMaterial = other.IgnoreTerrainMaterial ?? IgnoreTerrainMaterial,
        BuildInWater = other.BuildInWater ?? BuildInWater,
        ActiveAltarPlacement = other.ActiveAltarPlacement ?? ActiveAltarPlacement,
        IgnoreActiveAltarRemovalInhibitors = other.IgnoreActiveAltarRemovalInhibitors ?? IgnoreActiveAltarRemovalInhibitors,
        KeepBuildsOutsideBases = other.KeepBuildsOutsideBases ?? KeepBuildsOutsideBases,
        BuildCost = other.BuildCost ?? BuildCost, BuildRefund = other.BuildRefund ?? BuildRefund,
        FreeCrafting = other.FreeCrafting ?? FreeCrafting, KeepConsumables = other.KeepConsumables ?? KeepConsumables, DigDamage = other.DigDamage ?? DigDamage,
        DigRadius = other.DigRadius ?? DigRadius, RakeRadius = other.RakeRadius ?? RakeRadius,
        OvergrowthRadius = other.OvergrowthRadius ?? OvergrowthRadius, DecayRadius = other.DecayRadius ?? DecayRadius,
        MineAnyMaterial = other.MineAnyMaterial ?? MineAnyMaterial,
        Invulnerable = other.Invulnerable ?? Invulnerable, NoFallDamage = other.NoFallDamage ?? NoFallDamage, MinHealth = other.MinHealth ?? MinHealth,
        MinStamina = other.MinStamina ?? MinStamina, MinMana = other.MinMana ?? MinMana,
        FreezeShroudTimer = other.FreezeShroudTimer ?? FreezeShroudTimer, MinShroudTime = other.MinShroudTime ?? MinShroudTime,
        UnlimitedGliding = other.UnlimitedGliding ?? UnlimitedGliding, GlideSink = other.GlideSink ?? GlideSink,
        GlideBoost = other.GlideBoost ?? GlideBoost, GlideSteer = other.GlideSteer ?? GlideSteer,
        GlideTurn = other.GlideTurn ?? GlideTurn,
        NoGlider = other.NoGlider ?? NoGlider, FallSpeed = other.FallSpeed ?? FallSpeed,
        AirJumps = other.AirJumps ?? AirJumps, AirJumpSpeed = other.AirJumpSpeed ?? AirJumpSpeed,
        UpdraftsPerFlight = other.UpdraftsPerFlight ?? UpdraftsPerFlight,
        NoLandingRoll = other.NoLandingRoll ?? NoLandingRoll,
        LootReach = other.LootReach ?? LootReach, InstantPickup = other.InstantPickup ?? InstantPickup,
        Water = other.Water ?? Water,
        CharacterFlight = other.CharacterFlight ?? CharacterFlight,
        CharacterFlightTakeoff = other.CharacterFlightTakeoff ?? CharacterFlightTakeoff,
        FlightPose = other.FlightPose ?? FlightPose,
        FlightVerticalSpeed = other.FlightVerticalSpeed ?? FlightVerticalSpeed,
        FlightVerticalSprintFactor = other.FlightVerticalSprintFactor ?? FlightVerticalSprintFactor,
        NoClip = other.NoClip ?? NoClip,
        SkillCost = other.SkillCost ?? SkillCost,
        TravelFromShroud = other.TravelFromShroud ?? TravelFromShroud, TravelWhileFalling = other.TravelWhileFalling ?? TravelWhileFalling,
        TravelWhileGliding = other.TravelWhileGliding ?? TravelWhileGliding, TravelUnderWater = other.TravelUnderWater ?? TravelUnderWater,
        TravelWaitForGround = other.TravelWaitForGround ?? TravelWaitForGround,
        PlayerCompassDistance = other.PlayerCompassDistance ?? PlayerCompassDistance,
        PlayerNameplateDistance = other.PlayerNameplateDistance ?? PlayerNameplateDistance,
        PlayerNearDistance = other.PlayerNearDistance ?? PlayerNearDistance,
    };

    // m/s: from here an AirJumpSpeed gets a line in the log
    private const double AirJumpSpeedNoted = 100;

    // Values that are taken but fly at the glide's own bound, or that a character may not come back from: a line in the
    // log, never a refusal
    internal IEnumerable<string> Warnings()
    {
        static string? Odd(string name, double? factor, string at0, string below0, string fast) =>
            factor is { } f && double.IsFinite(f) && f is <= 0 or > GlideSteerRule.FastFactor
                ? $"{name}: x{f} is taken as asked; {(f == 0 ? at0 : f < 0 ? below0 : fast)}" : null;
        if (Odd("glideSteer.pullUpFactor", GlideSteer?.PullUpFactor, "S does not raise the nose", "S lowers the nose",
                "the nose rises far faster than a stick can follow") is { } up)
            yield return up;
        if (Odd("glideTurn.factor", GlideTurn?.Factor, "the glider does not turn", "the glider turns the other way",
                "the glider turns far faster than a stick can follow") is { } turn)
            yield return turn;
        if (Odd("glideTurn.factorWhileBack", GlideTurn?.FactorWhileBack, "the glider does not turn while Back is held",
                "the glider turns the other way while Back is held",
                "the glider turns far faster than a stick can follow while Back is held") is { } back)
            yield return back;
        if (AirJumpSpeed is > AirJumpSpeedNoted)
            yield return $"airJumpSpeed: {AirJumpSpeed} m/s is taken as asked; a character thrown up that fast can leave the world";
        foreach (var (name, metres) in LootReach?.Each() ?? [])
            if (metres is > LootReachRule.TriedMetres)
                yield return $"lootReach.{name}: {metres} m is taken as asked; nobody has tried more than {LootReachRule.TriedMetres} m, and every step searches that far";
        if (GlideBoost is not { } g) yield break;
        if (g.MinSpeed > GlideBoostRule.SpeedLimit)
            yield return $"glideBoost.minSpeed: {g.MinSpeed} m/s flies as {GlideBoostRule.SpeedLimit} m/s";
        if (g.DiveMaxSpeed > GlideBoostRule.SpeedLimit)
            yield return $"glideBoost.diveMaxSpeed: {g.DiveMaxSpeed} m/s flies as {GlideBoostRule.SpeedLimit} m/s";
        if (g.DiveThrust > GlideBoostRule.AccelLimit)
            yield return $"glideBoost.diveThrust: {g.DiveThrust} m/s² flies as {GlideBoostRule.AccelLimit} m/s²";
    }

    /// <summary>Out-of-range values, by member name; empty when the rules are fine.</summary>
    public IReadOnlyList<string> Problems()
    {
        var p = new List<string>();
        void Mult(string name, double? v)
        {
            if (v is { } x && (!double.IsFinite(x) || x < 0)) p.Add($"{name}: {x} is not a multiplier (0 or more)");
        }
        void Frac(string name, double? v)
        {
            if (v is { } x && (!double.IsFinite(x) || x < 0 || x > 1)) p.Add($"{name}: {x} is not a fraction 0..1");
        }
        Mult("buildCost", BuildCost);
        if (ActiveAltarPlacement is { } placement && (placement & ~KnownActiveAltarPlacementRules) != 0)
            p.Add("activeAltarPlacement: unknown flags");
        Mult("buildRefund", BuildRefund);
        Mult("digDamage", DigDamage);
        void Radius(string name, double? v)
        {
            if (v is { } x && !(x >= ToolRadiusMinimum && x <= ToolRadiusLimit))
                p.Add($"{name}: {x} is not {ToolRadiusMinimum}..{ToolRadiusLimit} (x the game's radius)");
        }
        Radius("digRadius", DigRadius);
        Radius("rakeRadius", RakeRadius);
        Radius("overgrowthRadius", OvergrowthRadius);
        Radius("decayRadius", DecayRadius);
        Frac("minHealth", MinHealth);
        Frac("minStamina", MinStamina);
        Frac("minMana", MinMana);
        Frac("minShroudTime", MinShroudTime);
        Mult("glideSink", GlideSink);
        Mult("fallSpeed", FallSpeed);
        if (AirJumps is < 0) p.Add($"airJumps: {AirJumps} is not a number of jumps (0 or more)");
        if (UpdraftsPerFlight is < 0) p.Add($"updraftsPerFlight: {UpdraftsPerFlight} is not a number of updrafts (0 or more)");
        if (AirJumpSpeed is { } js && !(double.IsFinite(js) && js >= 0) && !double.IsPositiveInfinity(js))
            p.Add($"airJumpSpeed: {js} is not a speed (0 or more m/s)");
        if (LootReach is { } reach)
            foreach (var (name, v) in reach.Each())
                if (v is { } m && !(m > 0 && float.IsFinite((float)m)))
                    p.Add($"lootReach.{name}: {m} is not a distance (metres above 0)");
        if (FlightPose is { } pose && !Enum.IsDefined(pose)) p.Add($"flightPose: {(int)pose} is not a flight pose");
        if (FlightVerticalSpeed is { } vs && !(double.IsFinite(vs) && vs >= 0))
            p.Add($"flightVerticalSpeed: {vs} is not a speed (0 or more m/s)");
        Mult("flightVerticalSprintFactor", FlightVerticalSprintFactor);
        if (FallSpeed is > FallSpeedLimit) p.Add($"fallSpeed: {FallSpeed} is over {FallSpeedLimit} (x the game's fall)");
        if (GlideBoost is { } g)
        {
            Mult("glideBoost.thrust", g.Thrust);
            Mult("glideBoost.maxSpeed", g.MaxSpeed);
            Mult("glideBoost.lift", g.Lift);
            Mult("glideBoost.coast", g.Coast);
            Mult("glideBoost.climb", g.Climb);
            Mult("glideBoost.minSpeed", g.MinSpeed);
            Mult("glideBoost.diveThrust", g.DiveThrust);
            Mult("glideBoost.diveMaxSpeed", g.DiveMaxSpeed);
            if (g.MaxSpeed > GlideBoostRule.SpeedLimit) p.Add($"glideBoost.maxSpeed: {g.MaxSpeed} is over {GlideBoostRule.SpeedLimit} m/s");
            if (g.Climb > GlideBoostRule.SpeedLimit) p.Add($"glideBoost.climb: {g.Climb} is over {GlideBoostRule.SpeedLimit} m/s");
            if (g.MaxStrength is { } ms && (!double.IsFinite(ms) || ms < 1 || ms > GlideBoostRule.StrengthLimit))
                p.Add($"glideBoost.maxStrength: {ms} is not 1..{GlideBoostRule.StrengthLimit} (x the boost)");
        }
        if (GlideSteer is { } st && (!double.IsFinite(st.MaxClimbAngle) || st.MaxClimbAngle < 0 || st.MaxClimbAngle > GlideSteerRule.AngleLimit))
            p.Add($"glideSteer.maxClimbAngle: {st.MaxClimbAngle} is not 0..{GlideSteerRule.AngleLimit} degrees");
        if (GlideSteer is { PullUpFactor: { } pf } && !double.IsFinite(pf))
            p.Add($"glideSteer.pullUpFactor: {pf} is not a finite number");
        if (GlideTurn is { Factor: { } tf } && !double.IsFinite(tf))
            p.Add($"glideTurn.factor: {tf} is not a finite number");
        if (GlideTurn is { FactorWhileBack: { } bf } && !double.IsFinite(bf))
            p.Add($"glideTurn.factorWhileBack: {bf} is not a finite number");
        if (Water is { } w && (double.IsNaN(w.ChargesPerSecond) || w.ChargesPerSecond <= 0))
            p.Add($"water.chargesPerSecond: {w.ChargesPerSecond} must be more than 0 (Infinity keeps the containers full)");
        return p;
    }
}

/// <summary>Water a player's containers get back (Kiln.Items' refill policies, on the player's inventories).</summary>
public sealed record WaterRule
{
    /// <summary>Charges per second of game time; <c>Infinity</c> (the default) keeps the containers full.</summary>
    public double ChargesPerSecond { get; init; } = double.PositiveInfinity;

    /// <summary>The items refilled: debug names (<c>Tool_T1_WateringCan</c>, a mod's <c>&lt;mod&gt;.&lt;block&gt;</c>) or
    /// ids (<c>0x8ec15337</c>). Null or empty: every container that holds water.</summary>
    public IReadOnlyList<string>? Items { get; init; }

    /// <summary>True when the water never runs out: <see cref="ChargesPerSecond"/> is infinite.</summary>
    [JsonIgnore]
    public bool KeepsFull => double.IsPositiveInfinity(ChargesPerSecond);

    /// <summary>A rule that keeps the containers full.</summary>
    /// <param name="items">The items to refill, as in <see cref="Items"/>; none means every container that holds water.</param>
    public static WaterRule KeepFull(params string[] items) => new() { Items = items.Length == 0 ? null : items };

    /// <summary>A rule that gives water back at a fixed rate.</summary>
    /// <param name="chargesPerSecond">Charges per second of game time.</param>
    /// <param name="items">The items to refill, as in <see cref="Items"/>; none means every container that holds water.</param>
    public static WaterRule Rate(double chargesPerSecond, params string[] items) =>
        new() { ChargesPerSecond = chargesPerSecond, Items = items.Length == 0 ? null : items };

    /// <summary>Whether both rules have the same rate and the same items (the order of the items does not matter).</summary>
    public bool Equals(WaterRule? other) =>
        other is not null && ChargesPerSecond.Equals(other.ChargesPerSecond) && SameItems(Items, other.Items);

    /// <summary>A hash of the rate and the number of items.</summary>
    public override int GetHashCode() => HashCode.Combine(ChargesPerSecond, Items?.Count ?? 0);

    private static bool SameItems(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        (a is null || a.Count == 0) ? b is null || b.Count == 0 : b is not null && a.OrderBy(x => x).SequenceEqual(b.OrderBy(x => x));

    /// <summary>The rule as text: <c>keep full</c> or the rate, then the items in brackets.</summary>
    public override string ToString() =>
        (KeepsFull ? "keep full" : $"{ChargesPerSecond:0.##} charges/s") + (Items is { Count: > 0 } ? $" ({string.Join(", ", Items)})" : "");
}

/// <summary>Gliding like a plane (<see cref="PlayerRules.GlideBoost"/>): the glider's path takes its pitch from where the
/// player looks (a view within about 5 degrees of level flies level), climbing trades speed for height and diving height
/// for speed, and the sprint key pushes along the path. It runs the same way in the server's world and the player's own
/// prediction, so the server agrees with what the player sees.</summary>
public sealed record GlideBoostRule
{
    /// <summary>The fastest any rule may make a boosted glider, m/s.</summary>
    public const double SpeedLimit = 120;

    /// <summary>Acceleration along the glider's heading (it turns toward where the player looks) while sprint is held,
    /// m/s². It replaces the game's air drag along the heading, so it is the same with every glider. Default 15: about
    /// 1.6 s from a plain glide (11-20 m/s) to the default cap.</summary>
    public double Thrust { get; init; } = 15;

    /// <summary>The boost accelerates up to this speed, m/s (default 35). It only caps the push: speed from a dive stays.</summary>
    public double MaxSpeed { get; init; } = 35;

    /// <summary>Upward acceleration while boosting, m/s² (default 0: the boost goes where the glider points; a
    /// "jetpack" might use 8-10).</summary>
    public double Lift { get; init; }

    /// <summary>After letting go of sprint the glider slows down at most this fast, m/s² (default 8: about 2-3 s back
    /// to a plain glide; 0 = the game's drag, which stops a fast glider almost at once).</summary>
    public double Coast { get; init; } = 8;

    /// <summary>The fastest the glider climbs while the player looks up, m/s (default 15; 0 = it never climbs: looking up
    /// then only slows it). Boosting while looking up climbs at up to this rate; without the boost a climb lasts as long
    /// as the speed it trades.</summary>
    public double Climb { get; init; } = 15;

    /// <summary>The glider's lowest speed over the ground, m/s (default 0: none). A slower glider speeds up to it at
    /// 15 m/s², with or without sprint. It is let go of in a fall faster than 9 to 15 m/s, so a steep dive keeps its shape,
    /// and a glider that has stopped (against a wall) is not pushed. Held at <see cref="SpeedLimit"/>. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double MinSpeed { get; init; }

    /// <summary>Acceleration added while the glider dives (its nose 15 degrees or more below level, and falling), m/s²
    /// (default 0: a dive is the game's and the boost's own). It goes up to <see cref="DiveMaxSpeed"/>, with or without
    /// sprint. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double DiveThrust { get; init; }

    /// <summary>What <see cref="DiveThrust"/> goes up to, m/s (default 0: twice <see cref="MaxSpeed"/>). It never slows
    /// a faster glider. Held at <see cref="SpeedLimit"/>. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double DiveMaxSpeed { get; init; }

    /// <summary>The default boost: every value at its default.</summary>
    public static GlideBoostRule Default { get; } = new();

    /// <summary>The highest glider boost strength a player may pick in creative mode, 1 to 50; null (the default) = 50.
    /// Only the server's creative preset (<c>&lt;configDir&gt;/rules/creative.json</c>, <c>"glideBoost": { "maxStrength": 10 }</c>)
    /// reads it: the strength multiplies the boost's speeds and accelerations (x1 = these values, the default). A
    /// <see cref="RulesPolicy.MaxGlideSpeed"/> the server set to anything but its default lowers the cap further, to the
    /// strength that keeps the boost within it. Other rule sets keep it unread. Since 0.2.0-dev.32.17.</summary>
    public double? MaxStrength { get; init; }

    // ---- the boost strength (Creative's slider, since 0.2.0-dev.32.17): x1 to x50, set on Creative's own rule set and
    // applied by RulesLimits.Hold (after the default maxGlideSpeed; an explicit one holds the result as well); not JSON
    // (System.Text.Json skips internal members)

    internal const double StrengthLimit = 50;  // the top strength (glide_math.h kBoostSpeedLimit = 50 x today's 35 m/s)
    internal const double AccelLimit = 100;    // m/s², the native bound without GLIDE_STRENGTH (rules.cpp kMaxGlideAccel)
    internal const double BoostSpeedLimit = 1750, BoostAccelLimit = 5000;  // GLIDE_STRENGTH's bounds (rules.cpp, glide_math.h)

    /// <summary>x the boost (1 = its values as they are); held to 1..<see cref="StrengthLimit"/>.</summary>
    internal double Strength { get; init; } = 1;

    /// <summary>A strength as one the boost uses: a whole number 1..50 (NaN: 1).</summary>
    internal static double CleanStrength(double s) => double.IsNaN(s) ? 1 : Math.Round(Math.Clamp(s, 1, StrengthLimit));

    /// <summary>The cap of a creative preset's boost: <see cref="MaxStrength"/> as a strength (null or out of range: 50, 1).</summary>
    internal double StrengthCap => MaxStrength is { } m ? CleanStrength(m) : StrengthLimit;

    // The values as they fly at Strength: speeds and accelerations x the strength, from the native bounds without
    // GLIDE_STRENGTH (120 m/s, 100 m/s²) up to GLIDE_STRENGTH's (1750 m/s, 5000 m/s²). Strength 1 leaves the boost
    // exactly as it is (the native step too: no flag, so the native side holds it as before).
    internal GlideBoostRule Strengthened()
    {
        var s = CleanStrength(Strength);
        if (s == 1) return Strength == 1 ? this : this with { Strength = 1 };
        static double Speed(double v, double s) => Math.Min(Math.Min(v, SpeedLimit) * s, BoostSpeedLimit);
        static double Accel(double v, double s) => Math.Min(Math.Min(v, AccelLimit) * s, BoostAccelLimit);
        return this with
        {
            Thrust = Accel(Thrust, s), MaxSpeed = Speed(MaxSpeed, s), Lift = Accel(Lift, s), Coast = Accel(Coast, s),
            Climb = Speed(Climb, s), MinSpeed = Speed(MinSpeed, s), DiveThrust = Accel(DiveThrust, s),
            DiveMaxSpeed = Speed(DiveMaxSpeed, s), Strength = s,
        };
    }

    private string StrengthText => Strength > 1 ? $" (strength x{Strength:0.#})" : "";

    private string ShapeText => (MinSpeed > 0 ? $", at least {MinSpeed:0.#} m/s" : "") +
        (DiveThrust > 0 ? $", {DiveThrust:0.#} m/s² more in a dive" : "") +
        (DiveMaxSpeed > 0 ? $", dives up to {DiveMaxSpeed:0.#} m/s" : "");

    /// <summary>The boost's values as text, for logs.</summary>
    public override string ToString() =>
        $"boost {Thrust:0.#} m/s² up to {MaxSpeed:0.#} m/s" + (Lift > 0 ? $", lift {Lift:0.#} m/s²" : "") + $", coast {Coast:0.#} m/s²" +
        (Climb > 0 ? $", climbs up to {Climb:0.#} m/s" : ", no climbing") + ShapeText + StrengthText;

    // With GlideSteer: sprint along the nose, no plane path, no lift (glide_steer_math.h)
    internal string SteeredText() =>
        $"boost {Thrust:0.#} m/s² along the nose up to {MaxSpeed:0.#} m/s, coast {Coast:0.#} m/s²" +
        (Climb > 0 ? $", boosted climb up to {Climb:0.#} m/s" : ", no boosted climb") + ShapeText + StrengthText;
}

/// <summary>Steering the glider's own nose (<see cref="PlayerRules.GlideSteer"/>): S raises it, a centred stick holds
/// the pitch, W dives as in the game. The game's own glide (its thrust along the nose, its drag, gravity) follows the
/// real pitch, so climbing steeply costs speed and diving gives it; it runs the same in the server's world and the
/// player's own prediction.</summary>
public sealed record GlideSteerRule
{
    /// <summary>The highest <see cref="MaxClimbAngle"/>, degrees: never straight up, where the game's pitch measure
    /// folds over.</summary>
    public const double AngleLimit = 85;

    // past this a pull-up or turn factor is warned about: nothing is held back
    internal const double FastFactor = 10;

    /// <summary>How far above level the nose may rise, degrees (0..85; default 85; 0 = up to level flight). The game's
    /// own glider never goes above 5 degrees nose down.</summary>
    public double MaxClimbAngle { get; init; } = AngleLimit;

    /// <summary>x the game's pitch rate while S raises the nose (null or 1: the game's, 85 to 70 degrees a second for T1
    /// to T4; 2 pulls up twice as fast, 0.5 half as fast; 0: S holds the nose where it is; below 0: S lowers it, to 80
    /// degrees nose down at most). Only what S does (turning has <see cref="PlayerRules.GlideTurn"/>): diving and
    /// letting go are the game's. Any finite number; for 0 or less, and past 10, the log has one line. Among rule sets
    /// the largest that is set wins. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PullUpFactor { get; init; }

    /// <summary>The default steering: every value at its default.</summary>
    public static GlideSteerRule Default { get; } = new();

    /// <summary>The steering as text, for logs.</summary>
    public override string ToString() => $"S raises the nose up to {MaxClimbAngle:0.#}°, centred holds, W dives" +
        (PullUpFactor is { } up && up != 1 ? $", pulls up x{up:0.##}" : "");
}

/// <summary>Turning the glider and diving on a held Forward (<see cref="PlayerRules.GlideTurn"/>), with or without
/// <see cref="PlayerRules.GlideSteer"/>. Only this player's glider is changed (the glider item every player shares is
/// untouched), and both sides read the same replicated input so the server and the player's prediction agree. Since 1.0.</summary>
public sealed record GlideTurnRule
{
    /// <summary>x the game's turn rate of this player's glider (null or 1: the game's, the glider item's own; 2 turns
    /// twice as fast, 0.5 half as fast, 0 not at all, below 0 the other way). Applies in both stick modes. Any finite
    /// number; for 0 or less, and past 10, the log has one line. Among rule sets the largest that is set wins. It has
    /// its own hook (<see cref="RulesStatus.GlideTurn"/>): on a server without it (<see cref="EffectiveRules.Denied"/>
    /// then has <c>glideTurnUnavailable</c>), and for a player whose game has not confirmed it, the glider turns as in
    /// the game. Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Factor { get; init; }

    /// <summary>x the game's turn rate while Back (S, or back on the movement stick in normal stick mode) is held; while
    /// held it takes the place of <see cref="Factor"/>. Null (the default): <see cref="Factor"/> counts. Any finite
    /// number; for 0 or less, and past 10, the log has one line. Among rule sets the largest that is set wins, merged
    /// apart from <see cref="Factor"/>. Shares <see cref="Factor"/>'s hook (<see cref="RulesStatus.GlideTurn"/>,
    /// <c>glideTurnUnavailable</c>). Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FactorWhileBack { get; init; }

    /// <summary>Whether Forward that is already held when the glider opens makes it dive. The game ignores a Forward held
    /// through the takeoff until the player lets go and presses again (false, the default: as in the game). True: the
    /// glider dives as soon as it is open. Among rule sets true wins. It has its own hook
    /// (<see cref="RulesStatus.GlideDive"/>; <c>glideDiveUnavailable</c>). Since 1.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DiveOnHeldForward { get; init; }

    /// <summary>The turning rule as text, for logs.</summary>
    public override string ToString()
    {
        var parts = new List<string>(3);
        if (Factor is { } f && f != 1) parts.Add($"turns x{f:0.##}");
        if (FactorWhileBack is { } b && (b != 1 || Factor is { } f2 && f2 != 1)) parts.Add($"turns x{b:0.##} while back");
        if (DiveOnHeldForward) parts.Add("a held forward dives");
        return parts.Count > 0 ? string.Join(", ", parts) : "game turn";
    }
}

/// <summary>A player's rules after every rule set that applies was combined, and the server's limits held.</summary>
public sealed record EffectiveRules
{
    /// <summary>The player entity these rules are for.</summary>
    public EntityId Player { get; init; }
    /// <summary>The building fly mode works outside bases too (<see cref="PlayerRules.FlyAnywhere"/>).</summary>
    public bool FlyAnywhere { get; init; }
    /// <summary>The character goes where the player flew and is put on the ground when the flight ends (<see cref="PlayerRules.FlightCarriesBody"/>).</summary>
    public bool FlightCarriesBody { get; init; }
    /// <summary>The player may build outside bases (<see cref="PlayerRules.BuildOutsideBases"/>).</summary>
    public bool BuildOutsideBases { get; init; }
    /// <summary>The player may build inside the game's no-build zones (<see cref="PlayerRules.IgnoreNoBuildZones"/>).</summary>
    public bool IgnoreNoBuildZones { get; init; }
    /// <summary>The player may build with enemies nearby (<see cref="PlayerRules.IgnoreEnemiesNearby"/>).</summary>
    public bool IgnoreEnemiesNearby { get; init; }
    /// <summary>The player may build inside the Shroud (<see cref="PlayerRules.BuildInShroud"/>).</summary>
    public bool BuildInShroud { get; init; }
    /// <summary>The player may build in other players' bases without their permission (<see cref="PlayerRules.IgnoreBasePermissions"/>).</summary>
    public bool IgnoreBasePermissions { get; init; }
    /// <summary>The player may build farther away than the game's reach (<see cref="PlayerRules.IgnoreTooFarAway"/>). Since 0.2.0-dev.32.2.</summary>
    public bool IgnoreTooFarAway { get; init; }
    /// <summary>The player may place where something already is (<see cref="PlayerRules.IgnoreAreaOccupied"/>). Since 0.2.0-dev.32.2.</summary>
    public bool IgnoreAreaOccupied { get; init; }
    /// <summary>The player may place on surfaces of any angle (<see cref="PlayerRules.IgnoreSurfaceAngle"/>). Since 0.2.0-dev.32.2.</summary>
    public bool IgnoreSurfaceAngle { get; init; }
    /// <summary>The player may place on any terrain material (<see cref="PlayerRules.IgnoreTerrainMaterial"/>). Since 0.2.0-dev.32.2.</summary>
    public bool IgnoreTerrainMaterial { get; init; }
    /// <summary>The player may build in water (<see cref="PlayerRules.BuildInWater"/>). Since 0.2.0-dev.32.2.</summary>
    public bool BuildInWater { get; init; }
    /// <summary>The combined flags requested through <see cref="PlayerRules.ActiveAltarPlacement"/>.</summary>
    public ActiveAltarPlacementRules ActiveAltarPlacement { get; init; }
    /// <summary>The scoped removal waiver requested through <see cref="PlayerRules.IgnoreActiveAltarRemovalInhibitors"/>.</summary>
    public bool IgnoreActiveAltarRemovalInhibitors { get; init; }
    /// <summary>What the player builds outside bases is kept in the save (<see cref="PlayerRules.KeepBuildsOutsideBases"/>).</summary>
    public bool KeepBuildsOutsideBases { get; init; }
    /// <summary>The multiplier on what placing takes from the inventory (<see cref="PlayerRules.BuildCost"/>). 1 is the game's own cost.</summary>
    public double BuildCost { get; init; } = 1;
    /// <summary>The multiplier on what dismantling and undo give back (<see cref="PlayerRules.BuildRefund"/>). 1 is the game's own refund.</summary>
    public double BuildRefund { get; init; } = 1;
    /// <summary>Crafting takes no input costs (<see cref="PlayerRules.FreeCrafting"/>).</summary>
    public bool FreeCrafting { get; init; }
    /// <summary>Used consumables are not removed (<see cref="PlayerRules.KeepConsumables"/>).</summary>
    public bool KeepConsumables { get; init; }
    /// <summary>The multiplier on the damage the player's tools deal to terrain and building blocks (<see cref="PlayerRules.DigDamage"/>). 1 is the game's own damage.</summary>
    public double DigDamage { get; init; } = 1;
    /// <summary>The multiplier on the radius of the player's digging (<see cref="PlayerRules.DigRadius"/>),
    /// <see cref="PlayerRules.ToolRadiusMinimum"/> to <see cref="PlayerRules.ToolRadiusLimit"/>. 1 is the game's own. Since 0.2.0-dev.32.16.</summary>
    public double DigRadius { get; init; } = 1;
    /// <summary>The multiplier on the radius of the player's flattening (<see cref="PlayerRules.RakeRadius"/>). 1 is the game's own. Since 0.2.0-dev.32.16.</summary>
    public double RakeRadius { get; init; } = 1;
    /// <summary>The multiplier on the radius of the player's overgrowth edits (<see cref="PlayerRules.OvergrowthRadius"/>). 1 is the game's own. Since 0.2.0-dev.32.16.</summary>
    public double OvergrowthRadius { get; init; } = 1;
    /// <summary>The multiplier on the radius of the player's decay edits (<see cref="PlayerRules.DecayRadius"/>). 1 is the game's own. Since 0.2.0-dev.32.16.</summary>
    public double DecayRadius { get; init; } = 1;
    /// <summary>The player's tools break any material (<see cref="PlayerRules.MineAnyMaterial"/>). Since 0.2.0-dev.32.16.</summary>
    public bool MineAnyMaterial { get; init; }
    /// <summary>The player takes no damage from hits (<see cref="PlayerRules.Invulnerable"/>).</summary>
    public bool Invulnerable { get; init; }
    /// <summary>The player takes no damage from falls (<see cref="PlayerRules.NoFallDamage"/>).</summary>
    public bool NoFallDamage { get; init; }
    /// <summary>The fraction of maximum health the player is kept at least at, 0 to 1 (<see cref="PlayerRules.MinHealth"/>). 0 keeps nothing.</summary>
    public double MinHealth { get; init; }
    /// <summary>The fraction of maximum stamina the player is kept at least at, 0 to 1 (<see cref="PlayerRules.MinStamina"/>). 0 keeps nothing.</summary>
    public double MinStamina { get; init; }
    /// <summary>The fraction of maximum mana the player is kept at least at, 0 to 1 (<see cref="PlayerRules.MinMana"/>). 0 keeps nothing.</summary>
    public double MinMana { get; init; }
    /// <summary>The Shroud timer does not go down in the Shroud (<see cref="PlayerRules.FreezeShroudTimer"/>).</summary>
    public bool FreezeShroudTimer { get; init; }
    /// <summary>The fraction of its maximum the Shroud timer never drops below, 0 to 1 (<see cref="PlayerRules.MinShroudTime"/>). 0 keeps nothing.</summary>
    public double MinShroudTime { get; init; }
    /// <summary>The glider never forces the player down for a gameplay reason (<see cref="PlayerRules.UnlimitedGliding"/>).</summary>
    public bool UnlimitedGliding { get; init; }
    /// <summary>The multiplier on how fast the glider sinks (<see cref="PlayerRules.GlideSink"/>). 1 is the game's own; 0 holds altitude.</summary>
    public double GlideSink { get; init; } = 1;
    /// <summary>The glider boost in force (<see cref="PlayerRules.GlideBoost"/>); null when no rule set asks for one.</summary>
    public GlideBoostRule? GlideBoost { get; init; }
    /// <summary>The glider steering in force (<see cref="PlayerRules.GlideSteer"/>); null when no rule set asks for it.</summary>
    public GlideSteerRule? GlideSteer { get; init; }
    /// <summary>The glider turning and held-dive rule in force (<see cref="PlayerRules.GlideTurn"/>); null when no rule set
    /// asks for any of its values. Since 1.0.</summary>
    public GlideTurnRule? GlideTurn { get; init; }
    /// <summary>The player cannot open the glider (<see cref="PlayerRules.NoGlider"/>). Since 0.2.0-dev.32.12.</summary>
    public bool NoGlider { get; init; }
    /// <summary>The multiplier on how fast the character falls outside a glide (<see cref="PlayerRules.FallSpeed"/>), 0 to
    /// <see cref="PlayerRules.FallSpeedLimit"/>. 1 is the game's own fall. Since 0.2.0-dev.32.12.</summary>
    public double FallSpeed { get; init; } = 1;
    /// <summary>The number of jumps in the air in force (<see cref="PlayerRules.AirJumps"/>); null is the game's own double
    /// jump. Since 1.0.</summary>
    public int? AirJumps { get; init; }
    /// <summary>The least upward speed of a jump from a fall in force (<see cref="PlayerRules.AirJumpSpeed"/>), m/s; null
    /// is the game's own. Since 1.0.</summary>
    public double? AirJumpSpeed { get; init; }
    /// <summary>The updrafts per flight in force (<see cref="PlayerRules.UpdraftsPerFlight"/>); null is the game's one.
    /// Since 1.0.</summary>
    public int? UpdraftsPerFlight { get; init; }
    /// <summary>The character does not roll when a glide ends on the ground (<see cref="PlayerRules.NoLandingRoll"/>).
    /// Since 1.0.</summary>
    public bool NoLandingRoll { get; init; }
    /// <summary>The loot reach in force (<see cref="PlayerRules.LootReach"/>); null when no rule set asks for one.
    /// Since 1.0.</summary>
    public LootReachRule? LootReach { get; init; }
    /// <summary>Loose items are picked up at once (<see cref="PlayerRules.InstantPickup"/>). Since 1.0.</summary>
    public bool InstantPickup { get; init; }
    /// <summary>The water refill in force (<see cref="PlayerRules.Water"/>); null when no rule set asks for one.</summary>
    public WaterRule? Water { get; init; }
    /// <summary>The character flight mode in force (<see cref="PlayerRules.CharacterFlight"/>); <see cref="CharacterFlightMode.Off"/> when none.</summary>
    public CharacterFlightMode CharacterFlight { get; init; }

    /// <summary>How character flight takes off for the player (<see cref="PlayerRules.CharacterFlightTakeoff"/>): a rule
    /// set's explicit choice, else the player's own (from their game), else <see cref="Kiln.CharacterFlightTakeoff.Jump"/>.
    /// <see cref="Kiln.CharacterFlightTakeoff.Jump"/> for a player whose game has no Kiln with the flight key. Since
    /// 0.2.0-dev.32.37.</summary>
    public CharacterFlightTakeoff CharacterFlightTakeoff { get; init; }

    /// <summary>How the character looks while it flies (<see cref="PlayerRules.FlightPose"/>): the last rule set's choice,
    /// else <see cref="Kiln.FlightPose.Superman"/>. The pose in effect: <see cref="Kiln.FlightPose.Superman"/> also where
    /// <see cref="Kiln.FlightPose.Levitate"/> is chosen but this server or the player's game cannot show it (that player
    /// flies as <see cref="Kiln.FlightPose.Superman"/> on both sides until their game confirms it). It changes nothing
    /// while there is no flight. Since 0.2.0-dev.32.37.</summary>
    public FlightPose FlightPose { get; init; }

    /// <summary>How fast the character flies up and down in m/s (<see cref="PlayerRules.FlightVerticalSpeed"/>): the last
    /// rule set's speed, else 8. 8 also for a player whose game does not read the speed (a Kiln before 0.2.0-dev.33.23,
    /// or one that has not said so yet), who flies at 8 m/s on the server too; while that player flies,
    /// <see cref="Denied"/> holds <c>flightVerticalSpeedUnavailable</c>. Past the float range it is the largest float.
    /// It changes nothing while there is no flight. Since 0.2.0-dev.33.23.</summary>
    public double FlightVerticalSpeed { get; init; } = RulesNativePart.DefaultFlightVerticalSpeed;

    /// <summary>x <see cref="FlightVerticalSpeed"/> while sprint is held (<see cref="PlayerRules.FlightVerticalSprintFactor"/>):
    /// the last rule set's factor, else 2.5. 2.5 also for a player whose game does not read it, as
    /// <see cref="FlightVerticalSpeed"/> (<c>flightVerticalSprintFactorUnavailable</c> in <see cref="Denied"/>). It changes
    /// nothing while there is no flight. Since 0.2.0-dev.33.23.</summary>
    public double FlightVerticalSprintFactor { get; init; } = RulesNativePart.DefaultFlightVerticalSprint;

    // With FlightKey: the player turned flight on with the flight key (their game says so over kiln:rules). Sent to the
    // native hooks as KILN_RULES_FLIGHT_ON on both sides; the server's rules still decide whether there is a flight at all.
    internal bool FlightOn { get; init; }

    /// <summary>The character flies without collision (<see cref="PlayerRules.NoClip"/>). False again after a death or
    /// a teleport, until a rule set asks anew.</summary>
    public bool NoClip { get; init; }

    /// <summary>The factor of the game's price that unlocking a skill node costs, 0 to 1 (<see cref="PlayerRules.SkillCost"/>);
    /// 1 when no rule set says. Since mod API 0.2.30.</summary>
    public double SkillCost { get; init; } = 1;

    /// <summary>Fast travel may start in the Shroud (<see cref="PlayerRules.TravelFromShroud"/>). Since 1.0.</summary>
    public bool TravelFromShroud { get; init; }

    /// <summary>Fast travel may start while falling (<see cref="PlayerRules.TravelWhileFalling"/>). Since 1.0.</summary>
    public bool TravelWhileFalling { get; init; }

    /// <summary>Fast travel may start while gliding (<see cref="PlayerRules.TravelWhileGliding"/>). Since 1.0.</summary>
    public bool TravelWhileGliding { get; init; }

    /// <summary>Fast travel may start under water (<see cref="PlayerRules.TravelUnderWater"/>). Since 1.0.</summary>
    public bool TravelUnderWater { get; init; }

    /// <summary>The game's own fast travels wait until the destination is loaded
    /// (<see cref="PlayerRules.TravelWaitForGround"/>). Since 1.0.</summary>
    public bool TravelWaitForGround { get; init; }
    /// <summary>The local viewer's compass radius in metres; null keeps vanilla (200 m).
    /// Since 0.2.0-dev.32.2.</summary>
    public float? PlayerCompassDistance { get; init; }
    /// <summary>The local viewer's nameplate radius in metres; null keeps vanilla (70 m).
    /// Since 0.2.0-dev.32.2.</summary>
    public float? PlayerNameplateDistance { get; init; }
    /// <summary>The local viewer's near-flag radius in metres; null keeps vanilla (50 m).
    /// Since 0.2.0-dev.32.2.</summary>
    public float? PlayerNearDistance { get; init; }

    // Authored by the server from real altar bounds, then sent as the same flight bit to prediction. The actor's
    // IsNearBuildingZone is unsuitable: BuildOutsideBases can force it, and the client does not query server bases.
    internal bool FlightAreaAllowed { get; init; }

    /// <summary>The rule sets that applied, in the order they were set.</summary>
    public IReadOnlyList<RuleSet> From { get; init; } = Array.Empty<RuleSet>();

    /// <summary>What the server's limits or unavailable features took away, when they did.</summary>
    public IReadOnlyList<string> Denied { get; init; } = Array.Empty<string>();

    /// <summary>Rules that change nothing for <paramref name="player"/>: the game's own rules.</summary>
    /// <param name="player">The player entity.</param>
    public static EffectiveRules None(EntityId player) => new() { Player = player };

    /// <summary>True when nothing differs from the game's own rules.</summary>
    public bool IsDefault => !FlyAnywhere && !BuildOutsideBases && !IgnoreNoBuildZones && !IgnoreEnemiesNearby && !BuildInShroud &&
                             !IgnoreBasePermissions && !IgnoreTooFarAway && !IgnoreAreaOccupied && !IgnoreSurfaceAngle &&
                             !IgnoreTerrainMaterial && !BuildInWater && ActiveAltarPlacement == ActiveAltarPlacementRules.None &&
                             !IgnoreActiveAltarRemovalInhibitors && !KeepBuildsOutsideBases && BuildCost == 1 && BuildRefund == 1 && !FreeCrafting && !KeepConsumables && DigDamage == 1 &&
                             DigRadius == 1 && RakeRadius == 1 && OvergrowthRadius == 1 && DecayRadius == 1 && !MineAnyMaterial &&
                             !Invulnerable && !NoFallDamage && MinHealth == 0 && MinStamina == 0 && MinMana == 0 && !FreezeShroudTimer &&
                             MinShroudTime == 0 && !UnlimitedGliding && GlideSink == 1 && GlideBoost is null && GlideSteer is null &&
                             GlideTurn is null &&
                             !NoGlider && FallSpeed == 1 && AirJumps is null && AirJumpSpeed is null && UpdraftsPerFlight is null &&
                             !NoLandingRoll && LootReach is null && !InstantPickup &&
                             Water is null &&
                             CharacterFlight == CharacterFlightMode.Off && !NoClip && SkillCost == 1 &&
                             PlayerCompassDistance is null && PlayerNameplateDistance is null && PlayerNearDistance is null &&
                             !TravelFromShroud && !TravelWhileFalling && !TravelWhileGliding && !TravelUnderWater && !TravelWaitForGround;

    internal RulesNativePart Native => new(
        (FlyAnywhere ? RulesNative.FlyAnywhere : 0) | (BuildOutsideBases ? RulesNative.BuildOutsideBases : 0) |
        (IgnoreNoBuildZones ? RulesNative.IgnoreNoBuildZones : 0) | (IgnoreEnemiesNearby ? RulesNative.IgnoreEnemies : 0) |
        (BuildInShroud ? RulesNative.IgnoreShroud : 0) | (IgnoreBasePermissions ? RulesNative.IgnoreBasePermissions : 0) |
        (IgnoreTooFarAway ? RulesNative.IgnoreTooFar : 0) | (IgnoreAreaOccupied ? RulesNative.IgnoreOccupied : 0) |
        (IgnoreSurfaceAngle ? RulesNative.IgnoreSurfaceAngle : 0) | (IgnoreTerrainMaterial ? RulesNative.IgnoreTerrainMaterial : 0) |
        (BuildInWater ? RulesNative.IgnoreWater : 0) |
        (IgnoreActiveAltarRemovalInhibitors ? RulesNative.IgnoreActiveAltarRemoval : 0) |
        (FreezeShroudTimer ? RulesNative.ShroudFreeze : 0) | (UnlimitedGliding ? RulesNative.GlideUnlimited : 0) |
        (GlideBoost is not null ? RulesNative.GlideBoost : 0) | (GlideBoost is { Strength: > 1 } ? RulesNative.GlideStrength : 0) |
        (GlideSteer is not null ? RulesNative.GlideSteer : 0) |
        (FreeCrafting ? RulesNative.FreeCrafting : 0) | (KeepConsumables ? RulesNative.KeepConsumables : 0) |
        (FlightArmed ? RulesNative.CharacterFlight : 0) |
        (FlightArmed && CharacterFlightTakeoff == CharacterFlightTakeoff.FlightKey ? RulesNative.FlightKey : 0) |
        (FlightArmed && CharacterFlightTakeoff == CharacterFlightTakeoff.FlightKey && FlightOn ? RulesNative.FlightOn : 0) | (NoClip ? RulesNative.NoClip : 0) | (NoGlider ? RulesNative.NoGlider : 0) |
        (FlightArmed || NoClip ? PoseBits(FlightPose) : 0) |
        (MineAnyMaterial ? RulesNative.MineAny : 0) | (AirJumps is not null ? RulesNative.AirJumps : 0) |
        (UpdraftsPerFlight is not null ? RulesNative.Updrafts : 0) | (NoLandingRoll ? RulesNative.NoLandingRoll : 0),
        Single(BuildCost), Single(BuildRefund), Single(DigDamage), (float)MinShroudTime, Single(GlideSink),
        Single(GlideBoost?.Thrust ?? 0), Single(GlideBoost?.MaxSpeed ?? 0), Single(GlideBoost?.Lift ?? 0),
        Single(GlideBoost?.Coast ?? 0), Single(GlideBoost?.Climb ?? 0), (float)(GlideSteer?.MaxClimbAngle ?? 0),
        (float)SkillCost, PlayerCompassDistance: PlayerCompassDistance, PlayerNameplateDistance: PlayerNameplateDistance,
        PlayerNearDistance: PlayerNearDistance, FallSpeed: (float)FallSpeed, ActiveAltarPlacement: ActiveAltarPlacement,
        DigRadius: (float)DigRadius, RakeRadius: (float)RakeRadius, OvergrowthRadius: (float)OvergrowthRadius,
        DecayRadius: (float)DecayRadius,
        FlightVerticalSpeed: FlightArmed || NoClip ? Single(FlightVerticalSpeed) : RulesNativePart.DefaultFlightVerticalSpeed,
        FlightVerticalSprint: FlightArmed || NoClip ? Single(FlightVerticalSprintFactor) : RulesNativePart.DefaultFlightVerticalSprint,
        AirJumps: AirJumps is { } jumps ? Math.Max(jumps, 0) : 0,
        AirJumpSpeed: AirJumpSpeed is { } speed && speed > 0 ? Single(speed) : 0f,
        Updrafts: UpdraftsPerFlight is { } lifts ? Math.Max(lifts, 0) : 0,
        GlideMinSpeed: Single(GlideBoost?.MinSpeed ?? 0), GlideDiveThrust: Single(GlideBoost?.DiveThrust ?? 0),
        GlideDiveMax: Single(GlideBoost?.DiveMaxSpeed ?? 0),
        GlidePullUp: Factor(GlideSteer?.PullUpFactor), GlideTurn: Factor(GlideTurn?.Factor),
        GlideOptions: (GlideSteer?.PullUpFactor is not null ? RulesNative.GlidePullUpSet : 0u) |  // a set 1 beats a native mod's 0.5
            (GlideTurn?.Factor is not null ? RulesNative.GlideTurnSet : 0u) |
            (GlideTurn?.FactorWhileBack is not null ? RulesNative.GlideTurnBackSet : 0u) |
            (GlideTurn is { DiveOnHeldForward: true } ? RulesNative.GlideDiveOnHeld : 0u),
        GlideTurnBack: Factor(GlideTurn?.FactorWhileBack));

    // a steering factor, any sign: null is 0 without its bit
    private static float Factor(double? v) => (float)Math.Clamp(v ?? 0, -float.MaxValue, float.MaxValue);

    // A speed or factor as kiln.rules takes it: one past the float range is the largest float (no upper limit), never Infinity,
    // which kiln.rules reads as no value (a factor of 1, a boost of 0).
    internal static float Single(double v) => (float)Math.Min(v, float.MaxValue);

    // KILN_RULES_FLIGHT_POSE_*: sent only with a flight (CharacterFlight or NoClip), so the bits never stand alone.
    internal static uint PoseBits(FlightPose pose) => pose switch
    {
        FlightPose.Hover => RulesNative.FlightPoseHover,
        FlightPose.None => RulesNative.FlightPoseNone,
        FlightPose.Levitate => RulesNative.FlightPoseLevitate,
        _ => 0,
    };

    // The flight's vertical speed in the summary line where it is not the default ("up and down 3 m/s, x2 with sprint");
    // empty when it is.
    private string VerticalText
    {
        get
        {
            var speed = FlightVerticalSpeed != RulesNativePart.DefaultFlightVerticalSpeed;
            var sprint = FlightVerticalSprintFactor != RulesNativePart.DefaultFlightVerticalSprint;
            return (speed ? $"up and down {FlightVerticalSpeed:0.##} m/s" : "") + (speed && sprint ? ", " : "") +
                   (sprint ? $"{(speed ? "" : "up and down ")}x{FlightVerticalSprintFactor:0.##} with sprint" : "");
        }
    }

    // The CharacterFlight bit: anywhere, or inside a verified building area.
    private bool FlightArmed => CharacterFlight == CharacterFlightMode.Unlimited ||
                                CharacterFlight == CharacterFlightMode.BuildingArea && FlightAreaAllowed;

    /// <summary>The same values, ignoring <see cref="From"/>.</summary>
    public bool SameAs(EffectiveRules o) => this with { From = o.From, Denied = o.Denied } == o;

    /// <summary>A short description of what differs from the game's own rules; <c>the game's rules</c> when nothing does.</summary>
    public override string ToString()
    {
        if (IsDefault) return "the game's rules";
        var parts = new List<string>();
        if (FlyAnywhere) parts.Add(FlightCarriesBody ? "fly anywhere (landing where the flight ends)" : "fly anywhere");
        if (BuildOutsideBases) parts.Add("build outside bases" + (KeepBuildsOutsideBases ? " (kept)" : ""));
        if (IgnoreNoBuildZones) parts.Add("no-build zones ignored");
        if (IgnoreEnemiesNearby) parts.Add("build near enemies");
        if (BuildInShroud) parts.Add("build in the Shroud");
        if (IgnoreBasePermissions) parts.Add("build in others' bases");
        if (IgnoreTooFarAway) parts.Add("build too far away");
        if (IgnoreAreaOccupied) parts.Add("build in occupied space");
        if (IgnoreSurfaceAngle) parts.Add("any surface angle");
        if (IgnoreTerrainMaterial) parts.Add("any terrain material");
        if (BuildInWater) parts.Add("build in water");
        if (ActiveAltarPlacement != ActiveAltarPlacementRules.None) parts.Add($"altar placement: {ActiveAltarPlacement}");
        if (IgnoreActiveAltarRemovalInhibitors) parts.Add("ignore removal inhibitors in active altars");
        if (BuildCost != 1) parts.Add(BuildCost == 0 ? "free building" : $"building x{BuildCost:0.##}");
        if (BuildRefund != 1) parts.Add($"refunds x{BuildRefund:0.##}");
        if (FreeCrafting) parts.Add("free crafting");
        if (KeepConsumables) parts.Add("consumables kept");
        if (DigDamage != 1) parts.Add(DigDamage >= 1000 ? "instant mining" : $"dig x{DigDamage:0.##}");
        if (DigRadius != 1) parts.Add($"dig radius x{DigRadius:0.##}");
        if (RakeRadius != 1) parts.Add($"rake radius x{RakeRadius:0.##}");
        if (OvergrowthRadius != 1) parts.Add($"overgrowth radius x{OvergrowthRadius:0.##}");
        if (DecayRadius != 1) parts.Add($"decay radius x{DecayRadius:0.##}");
        if (MineAnyMaterial) parts.Add("mine any material");
        if (Invulnerable) parts.Add("invulnerable");
        else if (NoFallDamage) parts.Add("no fall damage");
        if (MinHealth > 0) parts.Add(MinHealth >= 1 ? "health full" : $"health >= {MinHealth:P0}");
        if (MinStamina > 0) parts.Add(MinStamina >= 1 ? "stamina full" : $"stamina >= {MinStamina:P0}");
        if (MinMana > 0) parts.Add(MinMana >= 1 ? "mana full" : $"mana >= {MinMana:P0}");
        if (FreezeShroudTimer) parts.Add("Shroud timer frozen");
        if (MinShroudTime > 0) parts.Add(MinShroudTime >= 1 ? "Shroud timer full" : $"Shroud timer >= {MinShroudTime:P0}");
        if (UnlimitedGliding) parts.Add("unlimited gliding");
        if (GlideSink != 1)
            parts.Add(GlideSink != 0 ? $"glide sink x{GlideSink:0.##}" : GlideSteer is null ? "gliding holds altitude" : "no gravity while gliding");
        if (GlideSteer is { } st) parts.Add("glider steering (" + st + ")");
        if (GlideTurn is { } gt) parts.Add("glider turning (" + gt + ")");
        if (GlideBoost is { } g) parts.Add("glide " + (GlideSteer is null ? g.ToString() : g.SteeredText()));
        if (NoGlider) parts.Add("no glider");
        if (FallSpeed != 1) parts.Add(FallSpeed == 0 ? "no falling" : $"falls x{FallSpeed:0.##}");
        if (AirJumps is { } n) parts.Add(n >= 250 ? "jumps in the air: no limit" : $"jumps in the air: {n}");
        if (AirJumpSpeed is { } up and > 0) parts.Add($"a jump from a fall at {up:0.##} m/s or more");
        if (UpdraftsPerFlight is { } u) parts.Add($"updrafts per flight: {u}");
        if (NoLandingRoll) parts.Add("no landing roll");
        if (LootReach is { } lr)
        {
            var reaches = new[] { ("loose items", lr.Loose), ("corpses", lr.Corpses), ("chests", lr.Chests), ("plants", lr.Plants) }
                .Where(x => x.Item2 is not null).Select(x => $"{x.Item1} {x.Item2:0.##} m");
            parts.Add("loot reach: " + string.Join(", ", reaches));
        }
        if (InstantPickup) parts.Add("instant pickup");
        if (Water is { } w) parts.Add("water: " + w);
        if (CharacterFlight != CharacterFlightMode.Off)
            parts.Add((CharacterFlight == CharacterFlightMode.BuildingArea ? "character flight (building areas" : "character flight (anywhere") +
                      (CharacterFlightTakeoff == CharacterFlightTakeoff.FlightKey ? FlightOn ? ", flight key: on" : ", flight key: off" : "") +
                      (FlightPose != FlightPose.Superman ? ", pose: " + FlightPose : "") + (VerticalText is { Length: > 0 } v ? ", " + v : "") + ")");
        if (NoClip) parts.Add(CharacterFlight == CharacterFlightMode.Off && VerticalText is { Length: > 0 } nv ? $"NoClip ({nv})" : "NoClip");
        if (SkillCost != 1) parts.Add(SkillCost == 0 ? "free skills" : $"skills x{SkillCost:0.##}");
        if (TravelFromShroud) parts.Add("travel from the Shroud");
        if (TravelWhileFalling) parts.Add("travel while falling");
        if (TravelWhileGliding) parts.Add("travel while gliding");
        if (TravelUnderWater) parts.Add("travel under water");
        if (TravelWaitForGround) parts.Add("travel waits for the ground");
        if (PlayerCompassDistance is { } compass) parts.Add($"player compass {compass:0.##} m");
        if (PlayerNameplateDistance is { } nameplate) parts.Add($"player nameplate {nameplate:0.##} m");
        if (PlayerNearDistance is { } near) parts.Add($"player near {near:0.##} m");
        return string.Join(", ", parts);
    }
}

/// <summary>How <see cref="PlayerRules"/> combine (pure: unit-tested without a game).</summary>
internal static class RulesMath
{
    public static EffectiveRules Combine(EntityId player, IReadOnlyList<(RuleSet? Set, PlayerRules Rules)> sets, RulesLimits limits,
        CharacterFlightTakeoff pick = CharacterFlightTakeoff.Jump) =>
        limits.Hold(CombineRaw(player, sets, pick));

    internal static EffectiveRules CombineRaw(EntityId player, IReadOnlyList<(RuleSet? Set, PlayerRules Rules)> sets,
        CharacterFlightTakeoff pick = CharacterFlightTakeoff.Jump)
    {
        bool Switch(Func<PlayerRules, bool?> get, bool fallback = false)
        {
            bool grant = false, deny = false;
            foreach (var (_, r) in sets)
            {
                var v = get(r);
                if (v == true) grant = true;
                else if (v == false) deny = true;
            }
            return !deny && (grant || fallback);
        }
        double Product(Func<PlayerRules, double?> get)
        {
            var m = 1.0;
            foreach (var (_, r) in sets)
                if (get(r) is { } v && double.IsFinite(v) && v >= 0)
                {
                    // Zero still wins if earlier positive factors overflowed: infinity * 0 would become NaN.
                    if (v == 0) return 0;
                    m *= v;
                }
            return m;
        }
        // a tool radius factor: the product of every factor above 0 (0, negative and NaN have no say), held to the range
        double Radius(Func<PlayerRules, double?> get)
        {
            var m = 1.0;
            foreach (var (_, r) in sets)
                if (get(r) is { } v && v > 0) m *= v;
            return Math.Clamp(m, PlayerRules.ToolRadiusMinimum, PlayerRules.ToolRadiusLimit);
        }
        double Smallest(Func<PlayerRules, double?> get)
        {
            var m = 1.0;
            foreach (var (_, r) in sets)
                if (get(r) is { } v && double.IsFinite(v)) m = Math.Min(m, Math.Clamp(v, 0, 1));
            return m;
        }
        float? Distance(Func<PlayerRules, float?> get)
        {
            float? smallest = null;
            foreach (var (_, r) in sets)
                if (get(r) is { } v) smallest = smallest is { } m ? Math.Min(m, v) : v;
            return smallest;
        }
        double Floor(Func<PlayerRules, double?> get)
        {
            var f = 0.0;
            foreach (var (_, r) in sets)
                if (get(r) is { } v && double.IsFinite(v)) f = Math.Max(f, Math.Clamp(v, 0, 1));
            return f;
        }

        var fly = Switch(r => r.FlyAnywhere);
        var outside = Switch(r => r.BuildOutsideBases);
        var altar = AltarPlacement(sets.Select(s => s.Rules.ActiveAltarPlacement));
        if (altar != ActiveAltarPlacementRules.None)
        {
            // A separate scope must not circumvent a rule set that specifically refuses a placement waiver.
            bool Allowed(Func<PlayerRules, bool?> get) => !sets.Any(s => get(s.Rules) == false);
            altar = LimitAltarPlacement(altar, Allowed(r => r.IgnoreNoBuildZones), Allowed(r => r.BuildInShroud),
                Allowed(r => r.IgnoreEnemiesNearby), Allowed(r => r.IgnoreTooFarAway), Allowed(r => r.IgnoreAreaOccupied),
                Allowed(r => r.IgnoreSurfaceAngle), Allowed(r => r.IgnoreTerrainMaterial), Allowed(r => r.BuildInWater));
        }
        var e = new EffectiveRules
        {
            Player = player,
            FlyAnywhere = fly,
            FlightCarriesBody = fly && Switch(r => r.FlightCarriesBody, fallback: true),
            BuildOutsideBases = outside,
            IgnoreNoBuildZones = Switch(r => r.IgnoreNoBuildZones),
            IgnoreEnemiesNearby = Switch(r => r.IgnoreEnemiesNearby),
            BuildInShroud = Switch(r => r.BuildInShroud),
            IgnoreBasePermissions = Switch(r => r.IgnoreBasePermissions),
            IgnoreTooFarAway = Switch(r => r.IgnoreTooFarAway),
            IgnoreAreaOccupied = Switch(r => r.IgnoreAreaOccupied),
            IgnoreSurfaceAngle = Switch(r => r.IgnoreSurfaceAngle),
            IgnoreTerrainMaterial = Switch(r => r.IgnoreTerrainMaterial),
            BuildInWater = Switch(r => r.BuildInWater),
            ActiveAltarPlacement = altar,
            IgnoreActiveAltarRemovalInhibitors = Switch(r => r.IgnoreActiveAltarRemovalInhibitors),
            KeepBuildsOutsideBases = Switch(r => r.KeepBuildsOutsideBases, fallback: outside),
            BuildCost = Product(r => r.BuildCost),
            BuildRefund = Product(r => r.BuildRefund),
            FreeCrafting = Switch(r => r.FreeCrafting),
            KeepConsumables = Switch(r => r.KeepConsumables),
            DigDamage = Product(r => r.DigDamage),
            DigRadius = Radius(r => r.DigRadius),
            RakeRadius = Radius(r => r.RakeRadius),
            OvergrowthRadius = Radius(r => r.OvergrowthRadius),
            DecayRadius = Radius(r => r.DecayRadius),
            MineAnyMaterial = Switch(r => r.MineAnyMaterial),
            Invulnerable = Switch(r => r.Invulnerable),
            NoFallDamage = Switch(r => r.NoFallDamage),
            MinHealth = Floor(r => r.MinHealth),
            MinStamina = Floor(r => r.MinStamina),
            MinMana = Floor(r => r.MinMana),
            FreezeShroudTimer = Switch(r => r.FreezeShroudTimer),
            MinShroudTime = Floor(r => r.MinShroudTime),
            UnlimitedGliding = Switch(r => r.UnlimitedGliding),
            GlideSink = Product(r => r.GlideSink),
            GlideBoost = Boost(sets.Select(s => s.Rules.GlideBoost)),
            GlideSteer = Steer(sets.Select(s => s.Rules.GlideSteer)),
            GlideTurn = Turn(sets.Select(s => s.Rules.GlideTurn)),
            NoGlider = Switch(r => r.NoGlider),
            FallSpeed = Math.Min(Product(r => r.FallSpeed), PlayerRules.FallSpeedLimit),
            AirJumps = Largest(sets.Select(s => s.Rules.AirJumps)),
            AirJumpSpeed = LargestSpeed(sets.Select(s => s.Rules.AirJumpSpeed)),
            UpdraftsPerFlight = Largest(sets.Select(s => s.Rules.UpdraftsPerFlight)),
            NoLandingRoll = Switch(r => r.NoLandingRoll),
            LootReach = Reach(sets.Select(s => s.Rules.LootReach)),
            InstantPickup = Switch(r => r.InstantPickup),
            Water = Water(sets.Select(s => s.Rules.Water)),
            CharacterFlight = Flight(sets.Select(s => s.Rules.CharacterFlight)),
            CharacterFlightTakeoff = Takeoff(sets.Select(s => s.Rules.CharacterFlightTakeoff)) ?? pick,
            FlightPose = Pose(sets.Select(s => s.Rules.FlightPose)),
            FlightVerticalSpeed = InFloat(Last(sets.Select(s => s.Rules.FlightVerticalSpeed)) ?? RulesNativePart.DefaultFlightVerticalSpeed),
            FlightVerticalSprintFactor = InFloat(Last(sets.Select(s => s.Rules.FlightVerticalSprintFactor)) ?? RulesNativePart.DefaultFlightVerticalSprint),
            NoClip = Switch(r => r.NoClip),
            SkillCost = Smallest(r => r.SkillCost),
            TravelFromShroud = Switch(r => r.TravelFromShroud),
            TravelWhileFalling = Switch(r => r.TravelWhileFalling),
            TravelWhileGliding = Switch(r => r.TravelWhileGliding),
            TravelUnderWater = Switch(r => r.TravelUnderWater),
            TravelWaitForGround = Switch(r => r.TravelWaitForGround),
            PlayerCompassDistance = Distance(r => r.PlayerCompassDistance),
            PlayerNameplateDistance = Distance(r => r.PlayerNameplateDistance),
            PlayerNearDistance = Distance(r => r.PlayerNearDistance),
            From = sets.Where(s => s.Set is not null).Select(s => s.Set!).ToArray(),
        };
        return e;
    }

    // AirJumps, AirJumpSpeed and UpdraftsPerFlight: the largest any rule set asks for; null when none does.
    private static int? Largest(IEnumerable<int?> values)
    {
        int? result = null;
        foreach (var v in values)
            if (v is { } x && x >= 0) result = result is { } r ? Math.Max(r, x) : x;
        return result;
    }

    // LootReach: the largest of each number any rule set asks for; null when none asks for any.
    private static LootReachRule? Reach(IEnumerable<LootReachRule?> rules)
    {
        var all = rules.Where(r => r is not null).Select(r => r!).ToArray();
        double? Most(Func<LootReachRule, double?> of) => all.Select(of).Where(v => v is > 0).DefaultIfEmpty(null).Max();
        var reach = new LootReachRule(Most(r => r.Loose), Most(r => r.Corpses), Most(r => r.Chests), Most(r => r.Plants));
        return reach is { Loose: null, Corpses: null, Chests: null, Plants: null } ? null : reach;
    }

    private static double? LargestSpeed(IEnumerable<double?> values)
    {
        double? result = null;
        foreach (var v in values)
            if (v is { } x && x > 0) result = result is { } r ? Math.Max(r, x) : x;
        return result;
    }

    private static ActiveAltarPlacementRules AltarPlacement(IEnumerable<ActiveAltarPlacementRules?> requests)
    {
        var result = ActiveAltarPlacementRules.None;
        foreach (var request in requests)
        {
            if (request == ActiveAltarPlacementRules.None) return ActiveAltarPlacementRules.None;
            result |= request.GetValueOrDefault() & PlayerRules.KnownActiveAltarPlacementRules;
        }
        return result;
    }

    internal static ActiveAltarPlacementRules LimitAltarPlacement(ActiveAltarPlacementRules altar, bool noBuildZones,
        bool shroud, bool enemies, bool tooFar, bool occupied, bool angle, bool terrain, bool water)
    {
        if (!noBuildZones) altar &= ~ActiveAltarPlacementRules.IgnoreNoBuildZones;
        if (!shroud) altar &= ~ActiveAltarPlacementRules.BuildInShroud;
        if (!enemies) altar &= ~ActiveAltarPlacementRules.IgnoreEnemiesNearby;
        if (!tooFar) altar &= ~ActiveAltarPlacementRules.IgnoreTooFarAway;
        if (!occupied) altar &= ~ActiveAltarPlacementRules.IgnoreAreaOccupied;
        if (!angle) altar &= ~ActiveAltarPlacementRules.IgnoreSurfaceAngle;
        if (!terrain) altar &= ~ActiveAltarPlacementRules.IgnoreTerrainMaterial;
        if (!water) altar &= ~ActiveAltarPlacementRules.BuildInWater;
        return altar;
    }

    // An explicit Off wins; else the widest mode asked for.
    public static CharacterFlightMode Flight(IEnumerable<CharacterFlightMode?> modes)
    {
        var best = CharacterFlightMode.Off;
        foreach (var m in modes)
        {
            if (m == CharacterFlightMode.Off) return CharacterFlightMode.Off;
            if (m == CharacterFlightMode.Unlimited) best = CharacterFlightMode.Unlimited;
            else if (m == CharacterFlightMode.BuildingArea && best == CharacterFlightMode.Off) best = CharacterFlightMode.BuildingArea;
        }
        return best;
    }

    // An explicit FlightKey wins, then an explicit Jump; null: no rule set says (the player's own choice applies).
    public static CharacterFlightTakeoff? Takeoff(IEnumerable<CharacterFlightTakeoff?> takeoffs)
    {
        CharacterFlightTakeoff? said = null;
        foreach (var t in takeoffs)
        {
            if (t == CharacterFlightTakeoff.FlightKey) return CharacterFlightTakeoff.FlightKey;
            if (t == CharacterFlightTakeoff.Jump) said = CharacterFlightTakeoff.Jump;
        }
        return said;
    }

    // The last rule set that names a pose (sets are in the order they were set); none: Superman. A value that is not a pose
    // has no say.
    public static FlightPose Pose(IEnumerable<FlightPose?> poses)
    {
        var pose = FlightPose.Superman;
        foreach (var p in poses)
            if (p is { } v && Enum.IsDefined(v)) pose = v;
        return pose;
    }

    // The last rule set that names a value (sets are in the order they were set); none: null. A value that is not a
    // speed or factor (negative, NaN, infinite) has no say. Since 0.2.0-dev.33.23 (the flight's vertical speed).
    public static double? Last(IEnumerable<double?> values)
    {
        double? last = null;
        foreach (var v in values)
            if (v is { } x && double.IsFinite(x) && x >= 0) last = x;
        return last;
    }

    // A speed or factor as kiln.rules flies it, so the read-back is what is in effect: past the float range the largest
    // float (no upper limit, never Infinity), and -0 as 0. Since 0.2.0-dev.33.23.
    public static double InFloat(double v) => v == 0 ? 0 : Math.Min(v, float.MaxValue);

    // The most generous of each value.
    public static GlideBoostRule? Boost(IEnumerable<GlideBoostRule?> rules)
    {
        GlideBoostRule? best = null;
        foreach (var b in rules)
        {
            if (b is null) continue;
            static double V(double v) => double.IsFinite(v) && v > 0 ? v : 0;
            best = best is null
                ? new GlideBoostRule
                {
                    Thrust = V(b.Thrust), MaxSpeed = V(b.MaxSpeed), Lift = V(b.Lift), Coast = V(b.Coast), Climb = V(b.Climb),
                    MinSpeed = V(b.MinSpeed), DiveThrust = V(b.DiveThrust), DiveMaxSpeed = V(b.DiveMaxSpeed),
                    Strength = GlideBoostRule.CleanStrength(b.Strength),
                }
                : new GlideBoostRule
                {
                    Thrust = Math.Max(best.Thrust, V(b.Thrust)), MaxSpeed = Math.Max(best.MaxSpeed, V(b.MaxSpeed)),
                    Lift = Math.Max(best.Lift, V(b.Lift)), Coast = Math.Max(best.Coast, V(b.Coast)), Climb = Math.Max(best.Climb, V(b.Climb)),
                    MinSpeed = Math.Max(best.MinSpeed, V(b.MinSpeed)), DiveThrust = Math.Max(best.DiveThrust, V(b.DiveThrust)),
                    DiveMaxSpeed = Math.Max(best.DiveMaxSpeed, V(b.DiveMaxSpeed)),
                    Strength = Math.Max(best.Strength, GlideBoostRule.CleanStrength(b.Strength)),
                };
        }
        return best;
    }

    // The larger of two factors that may be unset: null only when neither is set
    public static double? Larger(double? a, double? b) => a is null || b > a ? b ?? a : a;

    // The most generous: the largest angle (a value out of range counts as its nearest bound, NaN as 0).
    public static GlideSteerRule? Steer(IEnumerable<GlideSteerRule?> rules)
    {
        GlideSteerRule? best = null;
        foreach (var r in rules)
        {
            if (r is null) continue;
            var a = double.IsNaN(r.MaxClimbAngle) ? 0 : Math.Clamp(r.MaxClimbAngle, 0, GlideSteerRule.AngleLimit);
            var up = r.PullUpFactor is { } f && double.IsFinite(f) ? f : (double?)null;
            best = best is null
                ? new GlideSteerRule { MaxClimbAngle = a, PullUpFactor = up }
                : new GlideSteerRule { MaxClimbAngle = Math.Max(best.MaxClimbAngle, a), PullUpFactor = Larger(best.PullUpFactor, up) };
        }
        return best;
    }

    // GlideTurn: the largest plain Factor and largest FactorWhileBack separately; DiveOnHeldForward if any set asks; null when none does.
    public static GlideTurnRule? Turn(IEnumerable<GlideTurnRule?> rules)
    {
        double? factor = null, back = null;
        var dive = false;
        static double? Number(double? v) => v is { } f && double.IsFinite(f) ? f : null;
        foreach (var r in rules)
        {
            if (r is null) continue;
            factor = Larger(factor, Number(r.Factor));
            back = Larger(back, Number(r.FactorWhileBack));
            dive |= r.DiveOnHeldForward;
        }
        return factor is null && back is null && !dive ? null
            : new GlideTurnRule { Factor = factor, FactorWhileBack = back, DiveOnHeldForward = dive };
    }

    // The most generous: the fastest rate; the items of every rule set (any without a list means every container).
    public static WaterRule? Water(IEnumerable<WaterRule?> rules)
    {
        WaterRule? best = null;
        var all = false;
        var items = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in rules)
        {
            if (w is null || double.IsNaN(w.ChargesPerSecond) || w.ChargesPerSecond <= 0) continue;
            if (best is null || w.ChargesPerSecond > best.ChargesPerSecond) best = w;
            if (w.Items is not { Count: > 0 }) all = true;
            else items.UnionWith(w.Items);
        }
        return best is null ? null : new WaterRule { ChargesPerSecond = best.ChargesPerSecond, Items = all ? null : items.ToArray() };
    }
}

/// <summary>The server's limits on everyone's rules (<c>kiln/config/rules.json</c>), as plain values.</summary>
internal sealed record RulesLimits(bool AllowFlyAnywhere = true, bool AllowBuildOutsideBases = true, bool AllowIgnoreNoBuildZones = true,
    bool AllowIgnoreEnemiesNearby = true, bool AllowBuildInShroud = true, bool AllowIgnoreBasePermissions = false,
    bool AllowInvulnerable = true, double MinBuildCost = 0, double MaxDigDamage = 1000, double MaxStaminaFloor = 1,
    double MaxHealthFloor = 1, double MaxManaFloor = 1, bool AllowWater = true, bool AllowFreezeShroudTimer = true,
    double MaxShroudFloor = 1, bool AllowUnlimitedGliding = true, bool AllowGlideBoost = true, double MaxGlideSpeed = 60,
    bool AllowNoFallDamage = true, bool AllowFreeCrafting = true, bool AllowKeepConsumables = true, bool AllowCharacterFlight = true,
    bool AllowGlideSteer = true, double MaxGlideSteerAngle = GlideSteerRule.AngleLimit, bool AllowNoClip = false,
    double MinSkillCost = 0, bool AllowIgnoreTooFarAway = true, bool AllowIgnoreAreaOccupied = true, bool AllowIgnoreSurfaceAngle = true,
    bool AllowIgnoreTerrainMaterial = true, bool AllowBuildInWater = true, bool AllowActiveAltarPlacement = true,
    bool AllowIgnoreActiveAltarRemovalInhibitors = true, double MaxToolRadius = PlayerRules.ToolRadiusLimit,
    bool AllowMineAnyMaterial = true, bool AllowTravelFromShroud = true, bool AllowTravelWhileFalling = true,
    bool AllowTravelWhileGliding = true, bool AllowTravelUnderWater = true)
{
    public static readonly RulesLimits Default = new();

    // maxToolRadius as a factor 1..ToolRadiusLimit (NaN: 1); a smaller radius than the game's is never held
    private double ToolRadiusCap => double.IsNaN(MaxToolRadius) ? 1 : Math.Clamp(MaxToolRadius, 1, PlayerRules.ToolRadiusLimit);

    /// <summary>rules.json's default <c>maxGlideSpeed</c> (m/s).</summary>
    internal const double DefaultMaxGlideSpeed = 60;

    /// <summary>Whether the server set <c>maxGlideSpeed</c> itself (any value but the default 60 m/s).</summary>
    internal bool GlideSpeedExplicit => MaxGlideSpeed != DefaultMaxGlideSpeed;

    // minSkillCost as a factor 0..1 (NaN: 0, the default)
    private double SkillCostFloor => double.IsNaN(MinSkillCost) ? 0 : Math.Clamp(MinSkillCost, 0, 1);

    // maxGlideSpeed as a speed 0..120 m/s
    private double GlideSpeedLimit => Math.Clamp(MaxGlideSpeed, 0, GlideBoostRule.SpeedLimit);

    // The boost as maxGlideSpeed holds it at strength 1 (MaxSpeed and Climb, as before the strength existed).
    private GlideBoostRule HeldAtOne(GlideBoostRule g) =>
        g with
        {
            MaxSpeed = Math.Min(g.MaxSpeed, GlideSpeedLimit), Climb = Math.Min(g.Climb, GlideSpeedLimit),
            MinSpeed = Math.Min(g.MinSpeed, GlideSpeedLimit), DiveMaxSpeed = Math.Min(g.DiveMaxSpeed, GlideSpeedLimit),
        };

    /// <summary>The highest boost strength these limits leave a boost (before the strength): 1 when the boost is not
    /// allowed; with an explicit <see cref="MaxGlideSpeed"/>, the whole strength that keeps its top speed and climb within
    /// it (1 when even x1 reaches it); otherwise 50.</summary>
    internal double GlideStrengthCap(GlideBoostRule? g)
    {
        if (!AllowGlideBoost || g is null) return 1;
        if (!GlideSpeedExplicit) return GlideBoostRule.StrengthLimit;
        if (!double.IsFinite(MaxGlideSpeed)) return 1;  // a limit that cannot be read never lets a strength through
        var held = HeldAtOne(g);
        static double V(double v) => double.IsFinite(v) ? v : 0;
        var top = Math.Max(Math.Max(V(held.MaxSpeed), V(held.Climb)), Math.Max(V(held.MinSpeed), V(held.DiveMaxSpeed)));
        return top > 0 ? Math.Clamp(Math.Floor(GlideSpeedLimit / top), 1, GlideBoostRule.StrengthLimit) : 1;
    }

    // maxGlideSpeed holds the boost at strength 1 as before; then the strength (a Creative player's slider) multiplies it.
    // An explicit maxGlideSpeed (rules.json, not the default) also holds the strength to what keeps the final top speed
    // and climb within it, and the final values to it; with the default only the strength's own cap applies. Strength 1
    // leaves the boost exactly as 0.2.0-dev.32.15 held it (the accelerations too: the native side still holds those).
    private GlideBoostRule HoldBoost(GlideBoostRule g)
    {
        var held = HeldAtOne(g);
        if (held.Strength == 1) return held;
        if (GlideSpeedExplicit)
            held = held with { Strength = Math.Min(GlideBoostRule.CleanStrength(held.Strength), GlideStrengthCap(held)) };
        var strong = held.Strengthened();
        return GlideSpeedExplicit && strong.Strength > 1
            ? strong with
            {
                MaxSpeed = Math.Min(strong.MaxSpeed, GlideSpeedLimit), Climb = Math.Min(strong.Climb, GlideSpeedLimit),
                MinSpeed = Math.Min(strong.MinSpeed, GlideSpeedLimit), DiveMaxSpeed = Math.Min(strong.DiveMaxSpeed, GlideSpeedLimit),
            }
            : strong;
    }

    public EffectiveRules Hold(EffectiveRules e)
    {
        var denied = new List<string>();
        bool Cap(bool v, bool allowed, string name)
        {
            if (v && !allowed) denied.Add(name);
            return v && allowed;
        }
        var fly = Cap(e.FlyAnywhere, AllowFlyAnywhere, "flyAnywhere");
        var altar = AllowActiveAltarPlacement
            ? RulesMath.LimitAltarPlacement(e.ActiveAltarPlacement, AllowIgnoreNoBuildZones, AllowBuildInShroud,
                AllowIgnoreEnemiesNearby, AllowIgnoreTooFarAway, AllowIgnoreAreaOccupied, AllowIgnoreSurfaceAngle,
                AllowIgnoreTerrainMaterial, AllowBuildInWater)
            : ActiveAltarPlacementRules.None;
        if (altar != e.ActiveAltarPlacement) denied.Add("activeAltarPlacement");
        var r = e with
        {
            FlyAnywhere = fly,
            FlightCarriesBody = fly && e.FlightCarriesBody,
            BuildOutsideBases = Cap(e.BuildOutsideBases, AllowBuildOutsideBases, "buildOutsideBases"),
            IgnoreNoBuildZones = Cap(e.IgnoreNoBuildZones, AllowIgnoreNoBuildZones, "ignoreNoBuildZones"),
            IgnoreEnemiesNearby = Cap(e.IgnoreEnemiesNearby, AllowIgnoreEnemiesNearby, "ignoreEnemiesNearby"),
            BuildInShroud = Cap(e.BuildInShroud, AllowBuildInShroud, "buildInShroud"),
            IgnoreBasePermissions = Cap(e.IgnoreBasePermissions, AllowIgnoreBasePermissions, "ignoreBasePermissions"),
            IgnoreTooFarAway = Cap(e.IgnoreTooFarAway, AllowIgnoreTooFarAway, "ignoreTooFarAway"),
            IgnoreAreaOccupied = Cap(e.IgnoreAreaOccupied, AllowIgnoreAreaOccupied, "ignoreAreaOccupied"),
            IgnoreSurfaceAngle = Cap(e.IgnoreSurfaceAngle, AllowIgnoreSurfaceAngle, "ignoreSurfaceAngle"),
            IgnoreTerrainMaterial = Cap(e.IgnoreTerrainMaterial, AllowIgnoreTerrainMaterial, "ignoreTerrainMaterial"),
            BuildInWater = Cap(e.BuildInWater, AllowBuildInWater, "buildInWater"),
            ActiveAltarPlacement = altar,
            IgnoreActiveAltarRemovalInhibitors = Cap(e.IgnoreActiveAltarRemovalInhibitors,
                AllowIgnoreActiveAltarRemovalInhibitors, "ignoreActiveAltarRemovalInhibitors"),
            Invulnerable = Cap(e.Invulnerable, AllowInvulnerable, "invulnerable"),
            NoFallDamage = Cap(e.NoFallDamage, AllowNoFallDamage, "noFallDamage"),
            FreeCrafting = Cap(e.FreeCrafting, AllowFreeCrafting, "freeCrafting"),
            KeepConsumables = Cap(e.KeepConsumables, AllowKeepConsumables, "keepConsumables"),
            BuildCost = Math.Max(e.BuildCost, Math.Max(MinBuildCost, 0)),
            DigDamage = Math.Min(e.DigDamage, Math.Max(MaxDigDamage, 0)),
            DigRadius = Math.Min(e.DigRadius, ToolRadiusCap),
            RakeRadius = Math.Min(e.RakeRadius, ToolRadiusCap),
            OvergrowthRadius = Math.Min(e.OvergrowthRadius, ToolRadiusCap),
            DecayRadius = Math.Min(e.DecayRadius, ToolRadiusCap),
            MineAnyMaterial = Cap(e.MineAnyMaterial, AllowMineAnyMaterial, "mineAnyMaterial"),
            MinHealth = Math.Min(e.MinHealth, MaxHealthFloor),
            MinStamina = Math.Min(e.MinStamina, MaxStaminaFloor),
            MinMana = Math.Min(e.MinMana, MaxManaFloor),
            FreezeShroudTimer = Cap(e.FreezeShroudTimer, AllowFreezeShroudTimer, "freezeShroudTimer"),
            MinShroudTime = Math.Min(e.MinShroudTime, MaxShroudFloor),
            UnlimitedGliding = Cap(e.UnlimitedGliding, AllowUnlimitedGliding, "unlimitedGliding"),
            GlideBoost = e.GlideBoost is { } g && Cap(true, AllowGlideBoost, "glideBoost") ? HoldBoost(g) : null,
            GlideSteer = e.GlideSteer is { } st && Cap(true, AllowGlideSteer, "glideSteer")
                ? st with
                {
                    MaxClimbAngle = Math.Min(st.MaxClimbAngle,
                        double.IsFinite(MaxGlideSteerAngle) ? Math.Clamp(MaxGlideSteerAngle, 0, GlideSteerRule.AngleLimit) : 0),
                }
                : null,
            Water = AllowWater ? e.Water : null,
            CharacterFlight = e.CharacterFlight != CharacterFlightMode.Off && Cap(true, AllowCharacterFlight, "characterFlight")
                ? e.CharacterFlight : CharacterFlightMode.Off,
            NoClip = Cap(e.NoClip, AllowNoClip, "noClip"),
            SkillCost = Math.Max(e.SkillCost, SkillCostFloor),
            TravelFromShroud = Cap(e.TravelFromShroud, AllowTravelFromShroud, "travelFromShroud"),
            TravelWhileFalling = Cap(e.TravelWhileFalling, AllowTravelWhileFalling, "travelWhileFalling"),
            TravelWhileGliding = Cap(e.TravelWhileGliding, AllowTravelWhileGliding, "travelWhileGliding"),
            TravelUnderWater = Cap(e.TravelUnderWater, AllowTravelUnderWater, "travelUnderWater"),
        };
        if (e.SkillCost < SkillCostFloor) denied.Add("skillCost");
        if (Math.Max(Math.Max(e.DigRadius, e.RakeRadius), Math.Max(e.OvergrowthRadius, e.DecayRadius)) > ToolRadiusCap) denied.Add("toolRadius");
        if (e.Water is not null && !AllowWater) denied.Add("water");
        r = r with { KeepBuildsOutsideBases = r.KeepBuildsOutsideBases && r.BuildOutsideBases };
        return denied.Count == 0 ? r : r with { Denied = denied };
    }
}

/// <summary>Optional checks on ordinary object and hammer placements within an active Flame Altar's full bounds.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<ActiveAltarPlacementRules>))]
public enum ActiveAltarPlacementRules : uint
{
    /// <summary>Cancel the active altar placement flags from other rule sets.</summary>
    None = 0,
    /// <summary>Refuse ordinary placements whose known bounds are not fully inside one active Flame Altar's area.</summary>
    RequireFullCoverage = 1 << 0,
    /// <summary>Waive the placement refusal for the game's no-build zones.</summary>
    IgnoreNoBuildZones = 1 << 1,
    /// <summary>Allow placements inside the Shroud.</summary>
    BuildInShroud = 1 << 2,
    /// <summary>Waive the placement refusal while enemies are nearby.</summary>
    IgnoreEnemiesNearby = 1 << 3,
    /// <summary>Waive the placement refusal for a spot too far from the player.</summary>
    IgnoreTooFarAway = 1 << 4,
    /// <summary>Waive the placement refusal for an occupied area.</summary>
    IgnoreAreaOccupied = 1 << 5,
    /// <summary>Waive the placement refusal for a surface that is too steep.</summary>
    IgnoreSurfaceAngle = 1 << 6,
    /// <summary>Waive the placement refusal for an unsuitable terrain material.</summary>
    IgnoreTerrainMaterial = 1 << 7,
    /// <summary>Allow placements in water.</summary>
    BuildInWater = 1 << 8,
    /// <summary>Waive the placement refusal for the water source count.</summary>
    IgnoreWaterSourceLimit = 1 << 9,
    /// <summary>Waive the placement refusal for the tame animal count.</summary>
    IgnoreTameAnimalLimit = 1 << 10,
}

/// <summary>How <see cref="PlayerRules.CharacterFlight"/> lets the character fly.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CharacterFlightMode>))]
public enum CharacterFlightMode
{
    /// <summary>The game's own movement.</summary>
    Off = 0,
    /// <summary>Anywhere.</summary>
    Unlimited = 1,
    /// <summary>Only inside a base's building zone.</summary>
    BuildingArea = 2,
}

/// <summary>How a character looks while it flies (<see cref="PlayerRules.FlightPose"/>): which of the game's own animations
/// Kiln shows for character flight. Since 0.2.0-dev.32.37.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FlightPose>))]
public enum FlightPose
{
    /// <summary>The default: the game's sky-dive body (its long fall: tilted forward, arms out), still or moving; it banks
    /// into sideways movement.</summary>
    Superman = 0,
    /// <summary>Upright, treading the air (the game's swimming idle); moving, a swim stroke that leans into sideways
    /// movement.</summary>
    Hover = 1,
    /// <summary>Kiln shows nothing: the game's own animation, which has none for this flight (the last action's pose stays).
    /// For a mod that plays its own animation for the flight.</summary>
    None = 2,
    /// <summary>Hover upright in a relaxed pose without swimming or starting an action. Requires support on both the
    /// server and the flying player's game, otherwise uses <see cref="Superman"/>. Since 0.2.0-dev.32.38.</summary>
    Levitate = 3,
}

/// <summary>How character flight takes off (<see cref="PlayerRules.CharacterFlightTakeoff"/>). Since 0.2.0-dev.32.37.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CharacterFlightTakeoff>))]
public enum CharacterFlightTakeoff
{
    /// <summary>Airborne, the character takes off: a jump (or a step off a ledge) starts the flight. Jump climbs, sneak
    /// sinks. The default.</summary>
    Jump = 0,
    /// <summary>The player turns flight on and off with Kiln's flight key; a jump stays a jump while it is off. While it is
    /// on, the character walks, runs and sprints on the ground and takes off as soon as it leaves the ground; Kiln's up and
    /// down keys (controller Y and B by default) climb and sink, as do jump and sneak.</summary>
    FlightKey = 1,
}
