# Rules (Kiln.Rules)

## ActiveAltarPlacementRules `0.2.42` — Optional checks on ordinary object and hammer placements within an active Flame Altar's full bounds.
enum: None, RequireFullCoverage, IgnoreNoBuildZones, BuildInShroud, IgnoreEnemiesNearby, IgnoreTooFarAway, IgnoreAreaOccupied, IgnoreSurfaceAngle, IgnoreTerrainMaterial, BuildInWater, IgnoreWaterSourceLimit, IgnoreTameAnimalLimit

## AirColumn `0.2.80` — A vertical current in world metres.
- `AirColumn(WorldPosition Foot, double Ceiling, double Radius, double Speed, double Duration)`
- `Ceiling { get; init; } -> double` — Top Y in world metres, above Foot.Y.
- `Delay { get; init; } -> double` — Seconds from the call to the start.
- `Duration { get; init; } -> double` — Seconds from start to end, including the ramps.
- `Foot { get; init; } -> WorldPosition` — Centre at ground level.
- `HalfDepth { get; init; } -> double?` — Half the length along Z for a box.
- `Radius { get; init; } -> double` — Radius in metres, or half the width along X for a box.
- `RampIn { get; init; } -> double` — Seconds from zero to full speed.
- `RampOut { get; init; } -> double` — Seconds from full speed to zero.
- `SoftBottom { get; init; } -> double` — Metres above the foot over which the speed rises linearly from zero, up or down.
- `SoftEdge { get; init; } -> double` — Metres inside the side wall over which the speed rises linearly from zero.
- `SoftTop { get; init; } -> double` — Metres below the ceiling over which the speed falls linearly to zero, up or down.
- `Speed { get; init; } -> double` — Metres per second of air, negative for a downdraft.

## AirCurrent `0.2.80` — Control of a scheduled current.
- `Active { get; } -> bool` — True while scheduled, including before the start.
- `Dispose() -> void` — Withdraw the order.
- `Info { get; } -> AirCurrentInfo` — The most recent order.
- `Update(AirColumn column) -> bool` — Replace the column on the same connections, with a new start and duration.

## AirCurrentInfo `0.2.80` — A current the server scheduled.
- `Column { get; } -> AirColumn` — Its shape, strength and times.
- `EndClock { get; } -> long` — The first clock it no longer blows: after its duration, or sooner when it was withdrawn or a later version takes over.
- `Id { get; } -> ulong` — Stable through updates and unique in this process.
- `Owner { get; } -> string` — The mod that created the current.
- `Players { get; } -> IReadOnlyList<EntityId>?` — The original players, limited to those connections.
- `StartClock { get; } -> long` — The first clock it blows.
- `Withdrawn { get; } -> bool` — The current was called off, so `AirCurrentInfo.EndClock` can come before the end of its duration.

## AirCurrents `0.2.80` — World currents for open gliders.
- `static All { get; } -> IReadOnlyList<AirCurrentInfo>` — All live orders, including those announced for a future step.
- `static AnnouncedTo(EntityId player) -> IReadOnlyList<AirCurrentInfo>` — What a player's game was told and hasn't ended yet, first start first, for drawing it where it blows.
- `const Capability = "rules.air_currents" -> string` — Availability of the local movement stage and its clock.
- `static Clock { get; } -> long` — The clock now, in 60ths of a second, on the scale of `AirCurrentInfo.StartClock` and `AirCurrentInfo.EndClock`.
- `static Create(AirColumn column, IEnumerable<EntityId>? players = null) -> AirCurrent` — Schedule on the server.
- `static For(EntityId player) -> AirReading` — Read a player's support, current and contribution.
- `static Notice { get; } -> double` — Seconds between a call and the moment it counts, which every player's game needs to hear of it in time.
- `static Own { get; } -> IReadOnlyList<AirCurrentInfo>` — The calling mod's live orders.

## AirReading `0.2.80` — The last movement step and the checks for this connection.
- `Clock { get; } -> long` — The step's last input clock (60 Hz).
- `CurrentId { get; } -> ulong` — The strongest current at the step's last clock with air, or zero outside the air.
- `Disagreements { get; } -> long` — Matching input steps with different contributions, counted once per step since joining.
- `Lift { get; } -> double` — Signed metres added over the whole step, all `AirReading.Ticks` of it, before the game's collision check and limited...
- `LiftRate { get; } -> double` — `AirReading.Lift` as metres per second over the step, so Lift * 60 / Ticks.
- `PredictedLift { get; } -> double?` — The first prediction of that same step's lift in metres, when a matching report has arrived.
- `Speed { get; } -> double` — Signed speed of that current at that one clock, in metres per second, after the edges and ramps and before the limit...
- `Support { get; } -> AirSupport` — Whether this player's game applies currents.
- `Ticks { get; } -> int` — How long the step was, in 60ths of a second: one to three.

## AirSupport `0.2.80` — Whether a player's game can follow the server's air currents.
enum: Pending, Unavailable, Ready

## AltarClass `0.2.44` — What a mod marks a Flame Altar with.
- `Exempt { get; init; } -> RuleExemptions` — Who the class does not apply to (the host always).
- `Hidden { get; init; } -> bool` — Other players' games are not sent the altar nor its child entities (its map marker comes with the altar): only the...
- `Name { get; init; } -> string` — The class's name, as events and lists show it (empty: "altar" and the altar's entity).
- `NoTeleport { get; init; } -> bool` — Players who are not exempt cannot fast travel to the altar (the teleport is refused; a respawn there stands).
- `Uncounted { get; init; } -> bool` — The altar does not count toward the base limit, as far as the game's base structures allow: at most (16 - the altar...

## AltarClasses `0.2.44` — Altar classes: a mod marks a Flame Altar (admin hubs, event areas) so that players cannot fast travel to it, kept with the altar across restarts.
- `static All { get; } -> IReadOnlyList<AltarClassInfo>` — Every altar with a class.
- `static Available { get; } -> bool` — True when altar classes work here (`AltarClasses.Capability`).
- `const Capability = "rules.altar_classes" -> string` — The capability: classes are kept and their teleport gate holds.
- `static Get(EntityId altar) -> AltarClassInfo?` — `altar`'s class; null when it has none.
- `static HiddenAvailable { get; } -> bool` — True when `AltarClass.Hidden` works here (`AltarClasses.HiddenCapability`).
- `const HiddenCapability = "rules.altar_classes.hidden" -> string` — The capability of `AltarClass.Hidden`.
- `static Remove(EntityId altar) -> AltarClassResult` — Removes `altar`'s class (from the altar's kept data too).
- `static Room() -> AltarRoom` — How many more altars may be marked `AltarClass.Uncounted` now (for a "3 more altars can be left out" line), with the...
- `static Set(EntityId altar, AltarClass value) -> AltarClassResult` — Marks `altar` with `value` (replacing its class, whoever set it).
- `static UncountedAvailable { get; } -> bool` — True when `AltarClass.Uncounted` works here (`AltarClasses.UncountedCapability`).
- `const UncountedCapability = "rules.altar_classes.uncounted" -> string` — The capability of `AltarClass.Uncounted`.

## AltarClassInfo `0.2.44` — A Flame Altar's class as it stands.
- `Active { get; } -> bool` — True while it applies: its mod is loaded.
- `Altar { get; } -> EntityId` — The altar.
- `Class { get; } -> AltarClass` — The class as set.
- `DisplayName { get; } -> string` — Its name for players: `AltarClass.Name`, else "altar" and the entity.
- `Kept { get; } -> bool` — True when the class is kept with the altar for a restart (kiln.saves knows the altar by its template and place)...
- `Owner { get; } -> string` — The id of the mod that set the class.

## AltarClassResult `0.2.44` — The result of an `AltarClasses` call.
- `Altar { get; } -> EntityId` — The altar.
- `Ok { get; } -> bool` — True when `AltarClassResult.Status` is `AltarClassStatus.Ok`.
- `Reason { get; } -> string?` — Why not, in words; null when `AltarClassResult.Ok`.
- `Status { get; } -> AltarClassStatus` — What happened.

## AltarClassStatus `0.2.44` — What an `AltarClasses` call did.
enum: Ok, NotFound, NotAnAltar, PartUnavailable, ModUnloaded `1.0.0`

## AltarRoom `0.2.44` — How many more Flame Altars may be marked `AltarClass.Uncounted` now, and why not (`AltarClasses.Room`).
- `Available { get; } -> bool` — True when Uncounted works here and its room could be read now; false: `AltarRoom.Reason` says why.
- `Hard { get; } -> int` — The game's base structures, the hard cap on altars (16 on every build so far); -1 when unknown.
- `LeftOut { get; } -> int` — The altars Kiln took off the game's count in its last server step (0 before the first).
- `Limit { get; } -> int` — The game's altar limit at the world's Flame level; -1 when it cannot be read.
- `Reason { get; } -> string?` — Why no more altar may be marked Uncounted now, in plain words (Uncounted is off here, the limit cannot be read, or...
- `Room { get; } -> int` — How many more altars may be marked Uncounted now: `AltarRoom.Total` - `AltarRoom.Used`, never below 0; 0 when not...
- `Total { get; } -> int` — How many altars may be left out at the altar limit now: `AltarRoom.Hard` - `AltarRoom.Limit`, never below 0 (a...
- `Used { get; } -> int` — The altars marked Uncounted whose mod is loaded: each takes one place of `AltarRoom.Total`.

## AltarTeleportRefusedEvent `0.2.44` — A player was refused a fast travel to an altar whose class has `AltarClass.NoTeleport` (the teleport was canceled; the player stays where they are).
- `Altar { get; } -> AltarClassInfo` — The altar and its class.
- `From { get; } -> WorldPosition` — Where the player was.
- `Player { get; } -> EntityId` — The player.

## CharacterFlightMode — How `PlayerRules.CharacterFlight` lets the character fly.
enum: Off, Unlimited, BuildingArea

## CharacterFlightTakeoff `0.2.56` — How character flight takes off (`PlayerRules.CharacterFlightTakeoff`).
enum: Jump, FlightKey

## Creative — Creative mode for one player: the `creative` preset (`Rules.Preset`: Kiln's own, or the server's `<configDir>/rules/creative.json`) applied as a Kiln rule set for the...
- `static Effects(EntityId player) -> IReadOnlyList<CreativeEffectState>` `0.2.18` — Fresh status of every named effect, including locked/excluded effects.
- `static IsOn(EntityId player) -> bool` — Whether `player` is in creative mode.
- `const PermissionNode = "kiln.command.creative" -> string` — The command's permission node (level Admin; a hosted world's host and the console have it).
- `static Players { get; } -> IReadOnlyList<EntityId>` — The players in creative mode.
- `const PresetName = "creative" -> string` — The preset's name.
- `static Set(EntityId player, bool on) -> CreativeResult` — Turns creative mode on or off for `player`.
- `static SetEffect(EntityId player, string name, bool on) -> CreativeResult` `0.2.18` — Restores or withdraws one named effect on Creative's own live rule set.
- `static SetFlight(EntityId player, CharacterFlightMode mode) -> CreativeResult` — Sets how `player`'s character flies in creative mode (`PlayerRules.CharacterFlight` on their creative rule set).
- `static Status() -> string` — One line on who is in creative mode and which hooks work on this build.

## CreativeEffectState `0.2.18` — One Creative contribution.
- `CreativeEffectState(string Name, string Label, bool Requested, string Effective, string Restore, string? Locked, bool OtherOwners)`
- `Effective { get; init; } -> string` — Display text for the merged result the player gets now, after other rules and server limits.
- `Label { get; init; } -> string` — The effect's display name for menus.
- `Locked { get; init; } -> string?` — Null when the effect can be switched back on; otherwise the reason it can't (server preset or policy, a limit that...
- `Name { get; init; } -> string` — The effect's stable name, as /creative effect and `Creative.SetEffect` take it.
- `OtherOwners { get; init; } -> bool` — Whether other mods or rule sets also grant this effect for the player.
- `Requested { get; init; } -> bool` — Whether Creative itself currently grants this effect for the player.
- `Restore { get; init; } -> string` — Display text for what switching the effect back on would grant.

## CreativeResult — What `Creative.Set` did.
- `CreativeResult(bool Ok, bool On, string Message)`
- `Message { get; init; } -> string` — One line for the one who asked.
- `Ok { get; init; } -> bool` — False when it was refused (Message says why).
- `On { get; init; } -> bool` — Whether the player is in creative mode now.

## CreativeTools — Creative mode's tools beyond the rules: taking items from the game's catalogue, the time of day and the day and night cycle.
- `static CanGive(EntityId player) -> bool` — Whether `player` may take items: creative mode is on for them (which only an admin can turn on), and this build can...
- `static Catalog() -> IReadOnlyList<ItemInfo>` — The server's catalogue for the menu: every item of this world (mods' items included), without the game's debug, test...
- `static Found(EntityId player) -> IReadOnlyList<ItemId>?` — The catalogue items `player` has found: the game's item knowledge (keyed by the item id; set when the player picks...
- `static Give(EntityId player, ItemId item, int count = 1, int? level = null, ItemRarity? rarity = null) -> Task<CreativeResult>` — Gives `count` of `item` to the player, as a stack the game makes (gear with a level and rarity when given).
- `static Give(EntityId player, ItemId item, int count, int? level, ItemRarity? rarity, int upgrades, bool gemSlot) -> Task<CreativeResult>` — As `CreativeTools.Give`, for gear also with `upgrades` of its upgrades unlocked (5: all; each raises the level by 1...
- `static Give(EntityId player, ItemId item, int count, int? level, ItemRarity? rarity, int upgrades, bool gemSlot, SlotId? slot) -> Task<CreativeResult>` — As above, into `slot` of the player's own backpack first (the creative menu's backpack grid); the rest goes where...
- `const MaxGive = 9999 -> int` — Items one request may give at most.
- `static MayChangeTime(EntityId player) -> bool` — Whether `player` may change the world's time: they have the creative permission (`Creative.PermissionNode`; admins...
- `static SetCycle(EntityId player, TimeCycle cycle) -> CreativeResult` — Sets the day and night cycle (Normal, Stopped, Fast) for the whole world, for this session.
- `static SetCycle(TimeCycle cycle, string who) -> CreativeResult` — Sets the day and night cycle, with no check of who asks (see `CreativeTools.SetTime`).
- `static SetTime(EntityId player, double hours) -> CreativeResult` — Jumps the world's clock forward to `hours` (0..24).
- `static SetTime(double hours, string who) -> CreativeResult` — Jumps the world's clock forward to `hours`, with no check of who asks: for the console, commands that check their...

## EffectiveRules — A player's rules after every rule set that applies was combined, and the server's limits held.
- `ActiveAltarPlacement { get; init; } -> ActiveAltarPlacementRules` `0.2.42` — The combined flags requested through `PlayerRules.ActiveAltarPlacement`.
- `AirJumps { get; init; } -> int?` `1.0.0` — The number of jumps in the air in force (`PlayerRules.AirJumps`); null is the game's own double jump.
- `AirJumpSpeed { get; init; } -> double?` `1.0.0` — The least upward speed of a jump from a fall in force (`PlayerRules.AirJumpSpeed`), m/s; null is the game's own.
- `BuildCost { get; init; } -> double` — The multiplier on what placing takes from the inventory (`PlayerRules.BuildCost`).
- `BuildInShroud { get; init; } -> bool` — The player may build inside the Shroud (`PlayerRules.BuildInShroud`).
- `BuildInWater { get; init; } -> bool` `0.2.35` — The player may build in water (`PlayerRules.BuildInWater`).
- `BuildOutsideBases { get; init; } -> bool` — The player may build outside bases (`PlayerRules.BuildOutsideBases`).
- `BuildRefund { get; init; } -> double` — The multiplier on what dismantling and undo give back (`PlayerRules.BuildRefund`).
- `CharacterFlight { get; init; } -> CharacterFlightMode` — The character flight mode in force (`PlayerRules.CharacterFlight`); `CharacterFlightMode.Off` when none.
- `CharacterFlightTakeoff { get; init; } -> CharacterFlightTakeoff` `0.2.56` — How character flight takes off for the player (`PlayerRules.CharacterFlightTakeoff`): a rule set's explicit choice...
- `DecayRadius { get; init; } -> double` `0.2.44` — The multiplier on the radius of the player's decay edits (`PlayerRules.DecayRadius`).
- `Denied { get; init; } -> IReadOnlyList<string>` — What the server's limits or unavailable features took away, when they did.
- `DigDamage { get; init; } -> double` — The multiplier on the damage the player's tools deal to terrain and building blocks (`PlayerRules.DigDamage`).
- `DigRadius { get; init; } -> double` `0.2.44` — The multiplier on the radius of the player's digging (`PlayerRules.DigRadius`), `PlayerRules.ToolRadiusMinimum` to...
- `FallSpeed { get; init; } -> double` `0.2.40` — The multiplier on how fast the character falls outside a glide (`PlayerRules.FallSpeed`), 0 to...
- `FlightCarriesBody { get; init; } -> bool` — The character goes where the player flew and is put on the ground when the flight ends...
- `FlightPose { get; init; } -> FlightPose` `0.2.56` — How the character looks while it flies (`PlayerRules.FlightPose`): the last rule set's choice, else...
- `FlightVerticalSpeed { get; init; } -> double` `0.2.71` — How fast the character flies up and down in m/s (`PlayerRules.FlightVerticalSpeed`): the last rule set's speed, else 8.
- `FlightVerticalSprintFactor { get; init; } -> double` `0.2.71` — x `EffectiveRules.FlightVerticalSpeed` while sprint is held (`PlayerRules.FlightVerticalSprintFactor`): the last...
- `FlyAnywhere { get; init; } -> bool` — The building fly mode works outside bases too (`PlayerRules.FlyAnywhere`).
- `FreeCrafting { get; init; } -> bool` — Crafting takes no input costs (`PlayerRules.FreeCrafting`).
- `FreezeShroudTimer { get; init; } -> bool` — The Shroud timer does not go down in the Shroud (`PlayerRules.FreezeShroudTimer`).
- `From { get; init; } -> IReadOnlyList<RuleSet>` — The rule sets that applied, in the order they were set.
- `GlideBoost { get; init; } -> GlideBoostRule?` — The glider boost in force (`PlayerRules.GlideBoost`); null when no rule set asks for one.
- `GlideSink { get; init; } -> double` — The multiplier on how fast the glider sinks (`PlayerRules.GlideSink`).
- `GlideSteer { get; init; } -> GlideSteerRule?` — The glider steering in force (`PlayerRules.GlideSteer`); null when no rule set asks for it.
- `GlideTurn { get; init; } -> GlideTurnRule?` `1.0.0` — The glider turning and held-dive rule in force (`PlayerRules.GlideTurn`); null when no rule set asks for any of its...
- `IgnoreActiveAltarRemovalInhibitors { get; init; } -> bool` `0.2.42` — The scoped removal waiver requested through `PlayerRules.IgnoreActiveAltarRemovalInhibitors`.
- `IgnoreAreaOccupied { get; init; } -> bool` `0.2.35` — The player may place where something already is (`PlayerRules.IgnoreAreaOccupied`).
- `IgnoreBasePermissions { get; init; } -> bool` — The player may build in other players' bases without their permission (`PlayerRules.IgnoreBasePermissions`).
- `IgnoreEnemiesNearby { get; init; } -> bool` — The player may build with enemies nearby (`PlayerRules.IgnoreEnemiesNearby`).
- `IgnoreNoBuildZones { get; init; } -> bool` — The player may build inside the game's no-build zones (`PlayerRules.IgnoreNoBuildZones`).
- `IgnoreSurfaceAngle { get; init; } -> bool` `0.2.35` — The player may place on surfaces of any angle (`PlayerRules.IgnoreSurfaceAngle`).
- `IgnoreTerrainMaterial { get; init; } -> bool` `0.2.35` — The player may place on any terrain material (`PlayerRules.IgnoreTerrainMaterial`).
- `IgnoreTooFarAway { get; init; } -> bool` `0.2.35` — The player may build farther away than the game's reach (`PlayerRules.IgnoreTooFarAway`).
- `InstantPickup { get; init; } -> bool` `1.0.0` — Loose items are picked up at once (`PlayerRules.InstantPickup`).
- `Invulnerable { get; init; } -> bool` — The player takes no damage from hits (`PlayerRules.Invulnerable`).
- `IsDefault { get; } -> bool` — True when nothing differs from the game's own rules.
- `KeepBuildsOutsideBases { get; init; } -> bool` — What the player builds outside bases is kept in the save (`PlayerRules.KeepBuildsOutsideBases`).
- `KeepConsumables { get; init; } -> bool` — Used consumables are not removed (`PlayerRules.KeepConsumables`).
- `LootReach { get; init; } -> LootReachRule?` `1.0.0` — The loot reach in force (`PlayerRules.LootReach`); null when no rule set asks for one.
- `MineAnyMaterial { get; init; } -> bool` `0.2.44` — The player's tools break any material (`PlayerRules.MineAnyMaterial`).
- `MinHealth { get; init; } -> double` — The fraction of maximum health the player is kept at least at, 0 to 1 (`PlayerRules.MinHealth`).
- `MinMana { get; init; } -> double` — The fraction of maximum mana the player is kept at least at, 0 to 1 (`PlayerRules.MinMana`).
- `MinShroudTime { get; init; } -> double` — The fraction of its maximum the Shroud timer never drops below, 0 to 1 (`PlayerRules.MinShroudTime`).
- `MinStamina { get; init; } -> double` — The fraction of maximum stamina the player is kept at least at, 0 to 1 (`PlayerRules.MinStamina`).
- `NoClip { get; init; } -> bool` `0.2.2` — The character flies without collision (`PlayerRules.NoClip`).
- `NoFallDamage { get; init; } -> bool` — The player takes no damage from falls (`PlayerRules.NoFallDamage`).
- `NoGlider { get; init; } -> bool` `0.2.40` — The player cannot open the glider (`PlayerRules.NoGlider`).
- `NoLandingRoll { get; init; } -> bool` `1.0.0` — The character does not roll when a glide ends on the ground (`PlayerRules.NoLandingRoll`).
- `static None(EntityId player) -> EffectiveRules` — Rules that change nothing for `player`: the game's own rules.
- `OvergrowthRadius { get; init; } -> double` `0.2.44` — The multiplier on the radius of the player's overgrowth edits (`PlayerRules.OvergrowthRadius`).
- `Player { get; init; } -> EntityId` — The player entity these rules are for.
- `PlayerCompassDistance { get; init; } -> float?` `0.2.35` — The local viewer's compass radius in metres; null keeps vanilla (200 m).
- `PlayerNameplateDistance { get; init; } -> float?` `0.2.35` — The local viewer's nameplate radius in metres; null keeps vanilla (70 m).
- `PlayerNearDistance { get; init; } -> float?` `0.2.35` — The local viewer's near-flag radius in metres; null keeps vanilla (50 m).
- `RakeRadius { get; init; } -> double` `0.2.44` — The multiplier on the radius of the player's flattening (`PlayerRules.RakeRadius`).
- `SameAs(EffectiveRules o) -> bool` — The same values, ignoring `EffectiveRules.From`.
- `SkillCost { get; init; } -> double` `0.2.30` — The factor of the game's price that unlocking a skill node costs, 0 to 1 (`PlayerRules.SkillCost`); 1 when no rule...
- `TravelFromShroud { get; init; } -> bool` `1.0.0` — Fast travel may start in the Shroud (`PlayerRules.TravelFromShroud`).
- `TravelUnderWater { get; init; } -> bool` `1.0.0` — Fast travel may start under water (`PlayerRules.TravelUnderWater`).
- `TravelWaitForGround { get; init; } -> bool` `1.0.0` — The game's own fast travels wait until the destination is loaded (`PlayerRules.TravelWaitForGround`).
- `TravelWhileFalling { get; init; } -> bool` `1.0.0` — Fast travel may start while falling (`PlayerRules.TravelWhileFalling`).
- `TravelWhileGliding { get; init; } -> bool` `1.0.0` — Fast travel may start while gliding (`PlayerRules.TravelWhileGliding`).
- `UnlimitedGliding { get; init; } -> bool` — The glider never forces the player down for a gameplay reason (`PlayerRules.UnlimitedGliding`).
- `UpdraftsPerFlight { get; init; } -> int?` `1.0.0` — The updrafts per flight in force (`PlayerRules.UpdraftsPerFlight`); null is the game's one.
- `Water { get; init; } -> WaterRule?` — The water refill in force (`PlayerRules.Water`); null when no rule set asks for one.

## FlightPose `0.2.56` — How a character looks while it flies (`PlayerRules.FlightPose`): which of the game's own animations Kiln shows for character flight.
enum: Superman, Hover, None, Levitate `0.2.57`

## GlideBoostRule — Gliding like a plane (`PlayerRules.GlideBoost`): the glider's path takes its pitch from where the player looks (a view within about 5 degrees of level flies level)...
- `Climb { get; init; } -> double` — The fastest the glider climbs while the player looks up, m/s (default 15; 0 = it never climbs: looking up then only...
- `Coast { get; init; } -> double` — After letting go of sprint the glider slows down at most this fast, m/s2 (default 8: about 2-3 s back to a plain...
- `static Default { get; } -> GlideBoostRule` — The default boost: every value at its default.
- `DiveMaxSpeed { get; init; } -> double` `1.0.0` — What `GlideBoostRule.DiveThrust` goes up to, m/s (default 0: twice `GlideBoostRule.MaxSpeed`).
- `DiveThrust { get; init; } -> double` `1.0.0` — Acceleration added while the glider dives (its nose 15 degrees or more below level, and falling), m/s2 (default 0: a...
- `Lift { get; init; } -> double` — Upward acceleration while boosting, m/s2 (default 0: the boost goes where the glider points; a "jetpack" might use...
- `MaxSpeed { get; init; } -> double` — The boost accelerates up to this speed, m/s (default 35).
- `MaxStrength { get; init; } -> double?` `0.2.45` — The highest glider boost strength a player may pick in creative mode, 1 to 50; null (the default) = 50.
- `MinSpeed { get; init; } -> double` `1.0.0` — The glider's lowest speed over the ground, m/s (default 0: none).
- `const SpeedLimit = 120 -> double` — The fastest any rule may make a boosted glider, m/s.
- `Thrust { get; init; } -> double` — Acceleration along the glider's heading (it turns toward where the player looks) while sprint is held, m/s2.

## GlideSteerRule — Steering the glider's own nose (`PlayerRules.GlideSteer`): S raises it, a centred stick holds the pitch, W dives as in the game.
- `const AngleLimit = 85 -> double` — The highest `GlideSteerRule.MaxClimbAngle`, degrees: never straight up, where the game's pitch measure folds over.
- `static Default { get; } -> GlideSteerRule` — The default steering: every value at its default.
- `MaxClimbAngle { get; init; } -> double` — How far above level the nose may rise, degrees (0..85; default 85; 0 = up to level flight).
- `PullUpFactor { get; init; } -> double?` `1.0.0` — x the game's pitch rate while S raises the nose (null or 1: the game's, 85 to 70 degrees a second for T1 to T4; 2...

## GlideTurnRule `1.0.0` — Turning the glider and diving on a held Forward (`PlayerRules.GlideTurn`), with or without `PlayerRules.GlideSteer`.
- `DiveOnHeldForward { get; init; } -> bool` — Whether Forward that is already held when the glider opens makes it dive.
- `Factor { get; init; } -> double?` — x the game's turn rate of this player's glider (null or 1: the game's, the glider item's own; 2 turns twice as fast...
- `FactorWhileBack { get; init; } -> double?` — x the game's turn rate while Back (S, or back on the movement stick in normal stick mode) is held; while held it...

## LootReachRule `1.0.0` — How far a player collects (`PlayerRules.LootReach`), in metres above 0; a null number is the game's.
- `LootReachRule(double? Loose = null, double? Corpses = null, double? Chests = null, double? Plants = null)`
- `Chests { get; init; } -> double?` — Chests with the world's loot: Kiln opens and collects them by itself within this distance.
- `Corpses { get; init; } -> double?` — Corpses of creatures: Kiln collects them by itself within this distance.
- `Loose { get; init; } -> double?` — Items lying loose: the pickup radius of the game's own loot pass.
- `Plants { get; init; } -> double?` — Ripe wild plants: Kiln gathers them by itself within this distance.

## NoClip `0.2.2` — NoClip: a player's character flies through terrain, blocks and props (`PlayerRules.NoClip`).
- `static Available { get; } -> bool` — True when this build can do it (the capability `NoClip.Capability`).
- `const Capability = "rules.noclip" -> string` — The capability: this game build has the collision hook and character flight's hooks.
- `static Of(EntityId player) -> NoClipState` — How NoClip stands for `player` now.
- `const PermissionNode = "kiln.command.noclip" -> string` — The command's permission node (level Admin; a hosted world's host and the console have it).
- `static Set(EntityId player, bool on) -> NoClipResult` — Turns Kiln's NoClip switch for `player` on or off.
- `static SetQuietly(EntityId player, bool on) -> NoClipResult` `0.2.37` — Turns Kiln's NoClip switch on or off without the routine activation and deactivation chat notices (`NoClip.Set` and...

## NoClipEnd `0.2.2` — Why NoClip ended for a player (`PlayerNoClipEndedEvent`).
enum: RuleEnded, Death, Teleport, Left `0.2.3`

## NoClipResult `0.2.2` — What `NoClip.Set` did.
- `NoClipResult(bool Ok, bool On, string? Reason, string Message)`
- `Message { get; init; } -> string` — One line for the one who asked.
- `Ok { get; init; } -> bool` — False when turning it on was refused.
- `On { get; init; } -> bool` — Whether the player's rules carry NoClip now.
- `Reason { get; init; } -> string?` — Null when `Ok`; else `policy` (the server's rules.json), `client` (the player's game), `denied` (another rule set...

## NoClipState `0.2.2` — NoClip for one player (`NoClip.Of`).
- `NoClipState(EntityId Player, bool On, bool Active, ulong StepsSkipped, WorldPosition? LastFree, bool Restoring)`
- `Active { get; init; } -> bool` — The character is moving without collision right now: its last collision step was skipped.
- `LastFree { get; init; } -> WorldPosition?` — Where the character last was in open space while NoClip was on (where it started, at first).
- `On { get; init; } -> bool` — The player's rules carry NoClip (`EffectiveRules.NoClip`).
- `Player { get; init; } -> EntityId` — The player.
- `Restoring { get; init; } -> bool` — NoClip was turned off inside something: the rules no longer carry it (`On` is false), but the character is being...
- `StepsSkipped { get; init; } -> ulong` — Collision steps skipped for the character since the world started.

## PlayerNoClipEndedEvent `0.2.2` — NoClip ended for a player and collision is back.
- `Player { get; } -> EntityId` — The player.
- `Reason { get; } -> NoClipEnd` — Why it ended.
- `RestoredTo { get; } -> WorldPosition?` — Where Kiln put the character before collision returned, when it was inside something; else null.

## PlayerRules — What a rule set asks of the game for the players it applies to.
- `ActiveAltarPlacement { get; init; } -> ActiveAltarPlacementRules?` `0.2.42` — Rules for ordinary object and hammer placements whose entire bounds fit in one active Flame Altar's area.
- `AirJumps { get; init; } -> int?` `1.0.0` — How many times the character can jump while in the air, after a jump or after walking off a ledge, with no double...
- `AirJumpSpeed { get; init; } -> double?` `1.0.0` — The least upward speed, in metres per second, of a jump in the air made while the character is falling, so that...
- `BuildCost { get; init; } -> double?` — x what placing blocks, terrain and props takes from the inventory (0 = free; free also lifts the cursor's "missing...
- `BuildInShroud { get; init; } -> bool?` — Build inside the Shroud.
- `BuildInWater { get; init; } -> bool?` `0.2.35` — Build in water (the cursor's "cannot be placed in water").
- `BuildOutsideBases { get; init; } -> bool?` — Build outside bases (the game's "outside a building zone").
- `BuildRefund { get; init; } -> double?` — x what dismantling and undo give back.
- `CharacterFlight { get; init; } -> CharacterFlightMode?` — The character itself flies (not the building spark): airborne, it takes off; jump climbs, sneak sinks, sprint is...
- `CharacterFlightTakeoff { get; init; } -> CharacterFlightTakeoff?` `0.2.56` — How `PlayerRules.CharacterFlight` takes off: `CharacterFlightTakeoff.Jump` (any airborne step, the default) or...
- `static Creative { get; } -> PlayerRules` — Kiln's built-in "creative" preset: free flight and building anywhere outside other players' bases, nothing costs or...
- `static CreativeExtras { get; } -> PlayerRules` — What `/creative` requests in addition to the preset where it says nothing.
- `DecayRadius { get; init; } -> double?` `0.2.44` — x the radius in which the player's tools add or remove decay (the game's DecayAdd and DecayRemove edits).
- `DigDamage { get; init; } -> double?` — x the damage the player's tools deal to terrain and building blocks (1000 breaks anything breakable in one hit...
- `DigRadius { get; init; } -> double?` `0.2.44` — x the radius of the player's digging (the pickaxe and every other tool whose hit removes terrain).
- `FallSpeed { get; init; } -> double?` `0.2.40` — x how fast the character falls outside a glide (1 = the game's; 0.5 = half as fast, a floaty fall; 0 = it does not...
- `const FallSpeedLimit = 10 -> double` `0.2.40` — The fastest `PlayerRules.FallSpeed` any rule may give: 10 times the game's.
- `FlightCarriesBody { get; init; } -> bool?` — The character goes where the player flew: when the flight ends (the fly key, a hit, or the rule ending outside a...
- `FlightPose { get; init; } -> FlightPose?` `0.2.56` — How the character looks while it flies (`PlayerRules.CharacterFlight`, and `PlayerRules.NoClip`'s flight), from the...
- `FlightVerticalSpeed { get; init; } -> double?` `0.2.71` — How fast the character flies up and down, in m/s (`PlayerRules.CharacterFlight`, and `PlayerRules.NoClip`'s flight...
- `FlightVerticalSprintFactor { get; init; } -> double?` `0.2.71` — x `PlayerRules.FlightVerticalSpeed` while the player holds sprint in Kiln's flight.
- `FlyAnywhere { get; init; } -> bool?` — The game's building fly mode outside bases too (the game allows it only inside a base, for players with the building...
- `FreeCrafting { get; init; } -> bool?` — Requests crafting without input costs: a craft from a crafting menu (the inventory, a crafting station, an NPC...
- `FreezeShroudTimer { get; init; } -> bool?` — The Shroud timer does not go down while the player is in the Shroud, and the Shroud cannot kill them (the game kills...
- `static FromJson(string json) -> PlayerRules` — Reads rules from JSON (camelCase members, comments allowed).
- `GlideBoost { get; init; } -> GlideBoostRule?` — The glider flies like a plane: it climbs and dives where the player looks (climbing costs speed, diving gives it)...
- `GlideSink { get; init; } -> double?` — x how fast the glider sinks (1 = the game's; 0 = holds its altitude).
- `GlideSteer { get; init; } -> GlideSteerRule?` — The glider's own nose follows the movement keys: holding S raises it (up to `GlideSteerRule.MaxClimbAngle` above...
- `GlideTurn { get; init; } -> GlideTurnRule?` `1.0.0` — How fast this player's glider turns, and whether a Forward held through take-off dives at once, with or without...
- `IgnoreActiveAltarRemovalInhibitors { get; init; } -> bool?` `0.2.42` — Permit the game's pickup or dismantle check to ignore a build inhibitor for an ordinary target inside an active...
- `IgnoreAreaOccupied { get; init; } -> bool?` `0.2.35` — Place where something already is: blocks and props go into terrain, other blocks and props (the cursor's "not enough...
- `IgnoreBasePermissions { get; init; } -> bool?` — Build in other players' bases without their permission.
- `IgnoreEnemiesNearby { get; init; } -> bool?` — Build with enemies nearby.
- `IgnoreNoBuildZones { get; init; } -> bool?` — Build inside the game's no-build zones (around points of interest, dungeons, altars).
- `IgnoreSurfaceAngle { get; init; } -> bool?` `0.2.35` — Place on surfaces of any angle (the cursor's "surface angle not suitable").
- `IgnoreTerrainMaterial { get; init; } -> bool?` `0.2.35` — Place on any terrain material (the cursor's "terrain material unsuited").
- `IgnoreTooFarAway { get; init; } -> bool?` `0.2.35` — Build farther away than the game's reach (the cursor's "too far").
- `InstantPickup { get; init; } -> bool?` `1.0.0` — Loose items are picked up at once within the pickup distance instead of flying to the player.
- `Invulnerable { get; init; } -> bool?` — No damage from hits (Kiln.Combat's invulnerability).
- `KeepBuildsOutsideBases { get; init; } -> bool?` — Keep what the player builds outside bases in the save (the game saves terrain only inside bases): Kiln adds those...
- `KeepConsumables { get; init; } -> bool?` — Used consumables are not removed: fired arrows, thrown items and staff ammunition, food, drinks, potions and...
- `LootReach { get; init; } -> LootReachRule?` `1.0.0` — How far this player collects, in metres, with a number each for loose items, corpses, chests and plants; null...
- `MineAnyMaterial { get; init; } -> bool?` `0.2.44` — The player's tools break any material: where the game refuses a material for its hardness (an unbreakable one, or...
- `MinHealth { get; init; } -> double?` — Health is kept at least at this fraction of its max (1 = always full).
- `MinMana { get; init; } -> double?` — Mana is kept at least at this fraction of its max.
- `MinShroudTime { get; init; } -> double?` — The Shroud timer never drops below this fraction of its max (1 = always full): below it, it recovers at the game's...
- `MinStamina { get; init; } -> double?` — Stamina is kept at least at this fraction of its max (1 = never runs out).
- `NoClip { get; init; } -> bool?` `0.2.2` — The character moves through terrain, blocks and props: it flies as with `PlayerRules.CharacterFlight` (at once, from...
- `NoFallDamage { get; init; } -> bool?` — No damage from falls, from any height, and no hard-landing stagger (Kiln.Combat's fall event, canceled on the server).
- `NoGlider { get; init; } -> bool?` `0.2.40` — The player cannot open the glider: the game's own check of whether the glider may open (a glider equipped, in the...
- `NoLandingRoll { get; init; } -> bool?` `1.0.0` — The character does not roll on its own when a glide ends on the ground; the landing itself is the game's, as are its...
- `OvergrowthRadius { get; init; } -> double?` `0.2.44` — x the radius in which the player's tools add or remove overgrowth (the game's OvergrowthAdd and OvergrowthRemove edits).
- `PlayerCompassDistance { get; init; } -> float?` `0.2.35` — Other players' compass marks within this horizontal distance, in metres.
- `PlayerNameplateDistance { get; init; } -> float?` `0.2.35` — Other players' nameplates within this three-axis distance, in metres.
- `PlayerNearDistance { get; init; } -> float?` `0.2.35` — The client UI's near-player flag within this three-axis distance, in metres.
- `Problems() -> IReadOnlyList<string>` — Out-of-range values, by member name; empty when the rules are fine.
- `RakeRadius { get; init; } -> double?` `0.2.44` — x the radius of the player's flattening (the rake: the game's Flatten and FlattenHorizontal edits).
- `SkillCost { get; init; } -> double?` `0.2.30` — What unlocking a skill node costs, as a factor of the game's points: 0 = free, 0.5 = half, null = the game's.
- `ToJson() -> string` — These rules as indented JSON with camelCase members; members that are not set are left out.
- `const ToolRadiusLimit = 4 -> double` `0.2.44` — The largest tool radius factor any rule may give (`PlayerRules.DigRadius`, `PlayerRules.RakeRadius`...
- `const ToolRadiusMinimum = 0.25 -> double` `0.2.44` — The smallest tool radius factor any rule may give: a quarter of the game's radius.
- `TravelFromShroud { get; init; } -> bool?` `1.0.0` — The game's fast travel (the map's, an altar's) may start in the Shroud.
- `TravelUnderWater { get; init; } -> bool?` `1.0.0` — The game's fast travel may start under water; as `PlayerRules.TravelFromShroud` (`allowTravelUnderWater`).
- `TravelWaitForGround { get; init; } -> bool?` `1.0.0` — The game's own fast travels (the map's, an altar's) move this player only once the destination is loaded on the...
- `TravelWhileFalling { get; init; } -> bool?` `1.0.0` — The game's fast travel may start while the player is falling; as `PlayerRules.TravelFromShroud`...
- `TravelWhileGliding { get; init; } -> bool?` `1.0.0` — The game's fast travel may start while the glider is open; as `PlayerRules.TravelFromShroud`...
- `UnlimitedGliding { get; init; } -> bool?` — The glider never forces the player down for a gameplay reason: gliding costs no stamina and does not end when...
- `UpdraftsPerFlight { get; init; } -> int?` `1.0.0` — How many updrafts the glider gives in one flight, from leaving the ground to standing on it again: 1 is the game's...
- `Water { get; init; } -> WaterRule?` — The player's water containers get water back (Kiln.Items' refill policies).
- `With(PlayerRules other) -> PlayerRules` — These rules with every member `other` sets taking its place.
- `WithPlayerCompassDistance(float? distance) -> PlayerRules` `0.2.35` — These rules with the compass distance replaced (null clears this request).
- `WithPlayerNameplateDistance(float? distance) -> PlayerRules` `0.2.35` — These rules with the nameplate distance replaced (null clears this request).
- `WithPlayerNearDistance(float? distance) -> PlayerRules` `0.2.35` — These rules with the near-flag distance replaced (null clears this request).

## PlayerRulesChangedEvent — A player's rules changed (a rule set applied, updated, ended, or an area entered or left).
- `After { get; } -> EffectiveRules` — The player's rules after the change.
- `Before { get; } -> EffectiveRules` — The player's rules before the change.
- `Player { get; } -> EntityId` — The player entity whose rules changed.

## PlayerRuleZoneChangedEvent `0.2.44` — The rule zone that decides where a player stands changed (they walked in or out, or a zone changed around them).
- `From { get; } -> RuleZoneInfo?` — The zone before; null: none.
- `Player { get; } -> EntityId` — The player.
- `Rules { get; } -> ZoneRules` — The rules of `PlayerRuleZoneChangedEvent.To` that apply to this player (`ZoneRules.None` when exempt or none).
- `To { get; } -> RuleZoneInfo?` — The zone now; null: none.

## ProtectedTeleport `0.2.45` — A streaming-aware teleport with scoped landing protection (since 0.2.0-dev.32.17).
- `static Available { get; } -> bool` — True when protected teleports work here (the capability row is on).
- `const Capability = "rules.protected_teleport" -> string` — The capability row: on when kiln.rules' landing read, the NoGlider and FallSpeed hooks, Kiln.Combat's falls, the...
- `static readonly ConfirmTimeout -> TimeSpan` — How long the server's hooks and the player's game have to confirm the protection before anything moves (10 s).
- `static readonly MaxDuration -> TimeSpan` — The longest a trip's protection can live, whatever happens: its rule set expires by itself after this.
- `static readonly MaxSettle -> TimeSpan` — The longest `ProtectedTeleportOptions.Settle` (10 s).
- `static readonly MaxTimeout -> TimeSpan` — The longest `ProtectedTeleportOptions.Timeout` (2 minutes).
- `static readonly MinTimeout -> TimeSpan` — The shortest `ProtectedTeleportOptions.Timeout` (5 s).
- `static Of(EntityId player) -> ProtectedTrip?` — The player's trip that has not ended, or null.
- `static To(EntityId player, WorldPosition target, ProtectedTeleportOptions? options = null) -> ProtectedTrip` — Starts a protected teleport of `player` to `target` (metres).

## ProtectedTeleportOptions `0.2.45` — Options for `ProtectedTeleport.To`.
- `Checkpoint { get; init; } -> bool` — Set a replication checkpoint, as the game's fast travel does (`TeleportOptions.Checkpoint`).
- `static readonly Default -> ProtectedTeleportOptions` — The defaults: the ground search on, a replication checkpoint, 2 s of settling, 30 s to land, and back to the start...
- `FindGround { get; init; } -> bool` — The game's ground search at the destination (`TeleportOptions.FindGround`).
- `Recovery { get; init; } -> ProtectedTeleportRecovery` — What happens when `ProtectedTeleportOptions.Timeout` runs out.
- `Settle { get; init; } -> TimeSpan` — How long the player keeps NoFallDamage and NoGlider after landing, 0 to `ProtectedTeleport.MaxSettle`.
- `Timeout { get; init; } -> TimeSpan` — How long the destination may take to load and the player to land, from the move, `ProtectedTeleport.MinTimeout` to...
- `YawDegrees { get; init; } -> double?` — Face this heading (degrees about +Y) on arrival; null keeps the current orientation.

## ProtectedTeleportOutcome `0.2.45` — How a protected teleport ended.
enum: Landed, Recovered, Refused, NotMoved, TimedOut, Died, PlayerLeft, Interrupted, Canceled, WorldStopped

## ProtectedTeleportRecovery `0.2.45` — What a protected teleport does when the destination does not load in time.
enum: ReturnToStart, None

## ProtectedTeleportResult `0.2.45` — The end of a protected teleport (`ProtectedTrip.Completion`).
- `ProtectedTeleportResult(ProtectedTeleportOutcome Outcome, EntityId Player, WorldPosition Position, WorldPosition Target, string Reason, TimeSpan Elapsed, bool ClientConfirmed)`
- `ClientConfirmed { get; init; } -> bool` — The player's own game confirmed the protection and the ground (false for a character with no game, such as a lab's).
- `DisplayName { get; } -> string` — A name for logs and UI: the outcome, the player and where.
- `Elapsed { get; init; } -> TimeSpan` — From the call to the end.
- `Ok { get; } -> bool` — True when the player landed at the destination (`ProtectedTeleportOutcome.Landed`).
- `Outcome { get; init; } -> ProtectedTeleportOutcome` — How it ended.
- `Player { get; init; } -> EntityId` — The player.
- `Position { get; init; } -> WorldPosition` — Where the player is at the end (0 when unknown).
- `Reason { get; init; } -> string` — Why it did not land; "" when `ProtectedTeleportResult.Ok`.
- `Target { get; init; } -> WorldPosition` — The position asked for.

## ProtectedTrip `0.2.45` — One protected teleport (`ProtectedTeleport.To`): its phase, and its result when it ends.
- `Cancel() -> bool` — Ends the trip now: the protection goes at once, the player stays where they are, and the result is...
- `Completion { get; } -> Task<ProtectedTeleportResult>` — Completes once, on the tick thread, when the trip ends.
- `DisplayName { get; } -> string` — A name for logs and UI: the trip, the player, the target and the phase.
- `Id { get; } -> uint` — The trip's number, unique in the process (never 0).
- `Owner { get; } -> string` — Id of the mod that started it ("kiln" outside mod code); its rule set carries the same owner.
- `Phase { get; } -> ProtectedTripPhase` — Where it is now.
- `Player { get; } -> EntityId` — The player it moves.
- `Recovering { get; } -> bool` — True while it brings the player back to the start (the destination did not load in time).
- `Start { get; } -> WorldPosition` — Where the player was when it started (where `ProtectedTeleportRecovery.ReturnToStart` brings them).
- `Target { get; } -> WorldPosition` — The position asked for.

## ProtectedTripPhase `0.2.45` — Where a protected teleport is.
enum: Protecting, Moving, Streaming, Landing, Settling, Ended

## RuleExemptions `0.2.44` — Who a rule does not apply to.
- `Admins { get; init; } -> bool` — Players Kiln.Permissions counts as admins (an admin group, the game's admin rights).
- `Groups { get; init; } -> IReadOnlyCollection<string>` — Players in any of these Kiln.Permissions groups (`kiln/config/permissions.json`: their own, their server user...
- `static None { get; } -> RuleExemptions` — No exemptions (only the host).
- `Permission { get; init; } -> string?` — Players who have this permission node (`Permissions.Has`); null: none.
- `SteamIds { get; init; } -> IReadOnlyCollection<ulong>` — These players, by SteamID64.

## Rules — Per-player rules: what the game lets a player do (fly, build where, at what cost, how fast they mine) and what they never run out of (health, stamina, mana, water).
- `static Active { get; } -> IReadOnlyList<RuleSet>` — Every active rule set, in the order they were applied.
- `static Apply(EntityId player, PlayerRules rules, TimeSpan? duration = null, string? label = null) -> RuleSet` — Applies `rules` to one player (`RuleScope.ForPlayer`).
- `static Apply(RuleScope scope, PlayerRules rules, TimeSpan? duration = null, string? label = null) -> RuleSet` — Applies `rules` to `scope` until the returned handle is disposed, the calling mod unloads, `duration` runs out, or...
- `static Available { get; } -> bool` — True when the native kiln.rules service is loaded (its hooks may still be off: see `Rules.Status`).
- `const ChannelName = "kiln:rules" -> string` — The network channel a player's game applies its rules from (flight and the build cursor).
- `static ClientOf(EntityId player) -> RulesClient` — Whether a player's game applies the client-side half of the rules (flight, the build cursor).
- `static DefinePreset(string name, PlayerRules rules) -> IDisposable` — Defines a preset for as long as the calling mod is loaded (a server file of the same name wins).
- `static MineAnyMaterialAvailable { get; } -> bool` `0.2.44` — True when this build can let a player's tools break any material (the capability `Rules.MineAnyMaterialCapability`).
- `const MineAnyMaterialCapability = "rules.mine_any" -> string` `0.2.44` — The capability of `PlayerRules.MineAnyMaterial`: inside kiln.rules' terrain damage hook (with...
- `static Of(EntityId player) -> EffectiveRules` — A player's rules as they stand now (every rule set that applies, combined, the server's limits held).
- `static Policy { get; } -> RulesPolicy` — The server's limits on everyone's rules (`<configDir>/rules.json`; edits apply within a second), from the first...
- `static Preset(string name) -> PlayerRules?` — A named set of rules: `<configDir>/rules/<name>.json` on this server first, then one a mod defined...
- `static Presets { get; } -> IReadOnlyList<string>` — Names of every preset: the server's files, the mods', Kiln's.
- `static Status() -> RulesStatus?` — The native hooks' state and counters (null when kiln.rules is not loaded).
- `static ToolRadiusAvailable { get; } -> bool` `0.2.44` — True when this build scales the radius of a player's terraforming (the capability `Rules.ToolRadiusCapability`).
- `const ToolRadiusCapability = "rules.tool_radius" -> string` `0.2.44` — The capability of the tool radius rules (`PlayerRules.DigRadius`, `PlayerRules.RakeRadius`...

## RulesClient — Whether a player's game applies the client-side half of the rules.
enum: Unknown, Host, Kiln, KilnWithoutRules, Vanilla, Pending, Simulated

## RuleScope — Who a rule set applies to: one player, everyone, or the players inside an area (optionally only one of them).
- `static Box(WorldPosition min, WorldPosition max) -> RuleScope` — The players inside the box between two corners (given in any order).
- `Covers(EntityId player, WorldPosition? at) -> bool` — Whether the scope covers `player` at `at` (an area needs a position).
- `static Cylinder(WorldPosition center, double radius, double minY, double maxY) -> RuleScope` — An upright cylinder: `radius` around `center` (x, z), from `minY` to `maxY`.
- `static Everyone { get; } -> RuleScope` — Every player in the world.
- `static ForPlayer(EntityId player) -> RuleScope` — Only the player with this entity id.
- `IsArea { get; } -> bool` — True for an area scope: a sphere, a box or a cylinder.
- `Only(EntityId player) -> RuleScope` — This area, for one player only.
- `Player { get; } -> EntityId?` — Only this player entity (a player's entity id goes to the next player who joins after they leave: a player rule set...
- `static Sphere(WorldPosition center, double radius) -> RuleScope` — The players within `radius` metres of `center`.

## RuleSet — One mod's rules for a scope.
- `Active { get; } -> bool` — True until the set ends: it was disposed, it expired, or it was removed with its mod or its player.
- `Dispose() -> void` — Takes the rules away.
- `Expires { get; } -> DateTime?` — When it ends by itself (UTC), or null.
- `Id { get; } -> long` — A number that identifies this rule set, unique in the process.
- `Label { get; } -> string` — A name for the set, for logs and listings; empty when none was given.
- `Owner { get; } -> string` — Id of the mod that applied it ("kiln" outside mod code).
- `Rules { get; } -> PlayerRules` — The rules this set asks for.
- `Scope { get; } -> RuleScope` — Who the rules apply to.
- `Update(PlayerRules rules) -> void` — Changes the rules (same scope, owner and end).

## RulesPolicy — The server's limits on everyone's rules: `<configDir>/rules.json`.
- `AllowActiveAltarPlacement { get; set; } -> bool` `0.2.42` — Whether rule sets can use `PlayerRules.ActiveAltarPlacement`.
- `AllowBuildInShroud { get; set; } -> bool` — Players may build inside the Shroud (`PlayerRules.BuildInShroud`).
- `AllowBuildInWater { get; set; } -> bool` `0.2.35` — Players may build in water (`PlayerRules.BuildInWater`).
- `AllowBuildOutsideBases { get; set; } -> bool` — Players may build outside bases (`PlayerRules.BuildOutsideBases`).
- `AllowCharacterFlight { get; set; } -> bool` — The character itself may fly for a player (`PlayerRules.CharacterFlight`).
- `AllowFlyAnywhere { get; set; } -> bool` — Players may get the building fly mode outside bases (`PlayerRules.FlyAnywhere`).
- `AllowFreeCrafting { get; set; } -> bool` — Allows requesting `PlayerRules.FreeCrafting`: a craft from a crafting menu (the inventory, a crafting station, an...
- `AllowFreezeShroudTimer { get; set; } -> bool` — The Shroud timer may be frozen for a player (`PlayerRules.FreezeShroudTimer`).
- `AllowGlideBoost { get; set; } -> bool` — Holding sprint may push a glider along the view (`PlayerRules.GlideBoost`).
- `AllowGlideSteer { get; set; } -> bool` — The glider's own nose may be steered for a player (`PlayerRules.GlideSteer`).
- `AllowIgnoreActiveAltarRemovalInhibitors { get; set; } -> bool` `0.2.42` — Whether rule sets can use `PlayerRules.IgnoreActiveAltarRemovalInhibitors`.
- `AllowIgnoreAreaOccupied { get; set; } -> bool` `0.2.35` — Players may place where something already is (`PlayerRules.IgnoreAreaOccupied`).
- `AllowIgnoreBasePermissions { get; set; } -> bool` — Players may build in other players' bases without their permission (`PlayerRules.IgnoreBasePermissions`).
- `AllowIgnoreEnemiesNearby { get; set; } -> bool` — Players may build with enemies nearby (`PlayerRules.IgnoreEnemiesNearby`).
- `AllowIgnoreNoBuildZones { get; set; } -> bool` — Players may build in the game's no-build zones around points of interest, dungeons and altars...
- `AllowIgnoreSurfaceAngle { get; set; } -> bool` `0.2.35` — Players may place on surfaces of any angle (`PlayerRules.IgnoreSurfaceAngle`).
- `AllowIgnoreTerrainMaterial { get; set; } -> bool` `0.2.35` — Players may place on any terrain material (`PlayerRules.IgnoreTerrainMaterial`).
- `AllowIgnoreTooFarAway { get; set; } -> bool` `0.2.35` — Players may build farther away than the game's reach (`PlayerRules.IgnoreTooFarAway`).
- `AllowInvulnerable { get; set; } -> bool` — Players may be made invulnerable (`PlayerRules.Invulnerable`).
- `AllowKeepConsumables { get; set; } -> bool` — Allows requesting `PlayerRules.KeepConsumables`: arrows, ammunition, food and potions are not used up.
- `AllowMineAnyMaterial { get; set; } -> bool` `0.2.44` — A player's tools may break any material (`PlayerRules.MineAnyMaterial`).
- `AllowNoClip { get; set; } -> bool` `0.2.2` — A player may move through terrain, blocks and props (`PlayerRules.NoClip`, also `/noclip`).
- `AllowNoFallDamage { get; set; } -> bool` — Falls may do no damage for a player (`PlayerRules.NoFallDamage`).
- `AllowTravelFromShroud { get; set; } -> bool` `1.0.0` — Players may fast travel out of the Shroud where a rule asks (`PlayerRules.TravelFromShroud`).
- `AllowTravelUnderWater { get; set; } -> bool` `1.0.0` — Players may fast travel under water where a rule asks (`PlayerRules.TravelUnderWater`).
- `AllowTravelWhileFalling { get; set; } -> bool` `1.0.0` — Players may fast travel while falling where a rule asks (`PlayerRules.TravelWhileFalling`).
- `AllowTravelWhileGliding { get; set; } -> bool` `1.0.0` — Players may fast travel while gliding where a rule asks (`PlayerRules.TravelWhileGliding`).
- `AllowUnlimitedGliding { get; set; } -> bool` — Gliding may cost no stamina for a player (`PlayerRules.UnlimitedGliding`).
- `AllowWater { get; set; } -> bool` — Water containers may get water back (`PlayerRules.Water`).
- `MaxDigDamage { get; set; } -> double` — The highest dig damage multiplier any rule may give, 1 to 1000000 (1000 breaks anything breakable in one hit).
- `MaxGlideSpeed { get; set; } -> double` — The fastest a boosted glider may go, m/s, 0 to 120.
- `MaxGlideSteerAngle { get; set; } -> double` — How far above level a steered glider's nose may rise, degrees, 0 to 85 (85 is almost straight up, 0 is level at most).
- `MaxHealthFloor { get; set; } -> double` — The highest health floor any rule may keep, 0 to 1 (1 is full).
- `MaxManaFloor { get; set; } -> double` — The highest mana floor any rule may keep, 0 to 1 (1 is full).
- `MaxShroudFloor { get; set; } -> double` — The highest Shroud timer floor any rule may keep, 0 to 1 (1 is full).
- `MaxStaminaFloor { get; set; } -> double` — The highest stamina floor any rule may keep, 0 to 1 (1 is full).
- `MaxToolRadius { get; set; } -> double` `0.2.44` — The largest tool radius factor any rule may give (`PlayerRules.DigRadius`, `PlayerRules.RakeRadius`...
- `MinBuildCost { get; set; } -> double` — The lowest building cost multiplier any rule may give, 0 to 1000 (0 allows free building).
- `MinSkillCost { get; set; } -> double` `0.2.30` — The lowest `PlayerRules.SkillCost` any rule set may bring a player to, 0 to 1 (default 0: skills may be made free; 1...

## RulesStatus — The state of kiln.rules' hooks and counters (diagnostics).
- `RulesStatus(bool Flight, bool Placement, bool Costs, bool Mining, int Players, ulong FlyAllowed, ulong CursorCleared, ulong CostsScaled, ulong RefundsScaled, ulong DigsScaled, ulong Faults, string Detail)`
- `ActiveAltarPlacement { get; init; } -> bool` `0.2.42` — The native bounds check for `PlayerRules.ActiveAltarPlacement` is installed.
- `ActiveAltarRemoval { get; init; } -> bool` `0.2.42` — The native check for `PlayerRules.IgnoreActiveAltarRemovalInhibitors` is installed.
- `AirJumps { get; init; } -> bool` `1.0.0` — The hooks behind jumps in the air (`PlayerRules.AirJumps`, `PlayerRules.AirJumpSpeed`) are available on this build.
- `BuildingZone { get; init; } -> bool` — The server cursor's building-zone hook (BuildOutsideBases: the hammer's "Needs a Flame Altar nearby").
- `CharacterFlight { get; init; } -> bool` — Character flight's hooks (CharacterFlight): the locomotion state, gravity and the flying mover.
- `ConsumablesKept { get; init; } -> ulong` — Consume removals skipped so far.
- `Costs { get; init; } -> bool` — The material cost hooks work (BuildCost, BuildRefund).
- `CostsScaled { get; init; } -> ulong` — Material lists scaled when placing.
- `CraftButtons { get; init; } -> bool` — Game client: the crafting menus' dry run through kiln.items (Craft enabled without the materials with FreeCrafting).
- `CraftsFree { get; init; } -> ulong` — Recipe payments answered "paid" so far.
- `CursorCleared { get; init; } -> ulong` — Cursor evaluations where a refusal flag was cleared.
- `Detail { get; init; } -> string` — Native hook notes and the availability of player view distances, glider turning and held dive.
- `DigsScaled { get; init; } -> ulong` — Damage values scaled.
- `FallSpeed { get; init; } -> bool` `0.2.40` — The fall's gravity and top speed (`PlayerRules.FallSpeed`; gravity_apply_velocity_actor, with...
- `Faults { get; init; } -> ulong` — Hook bodies that faulted; the game's own path ran instead.
- `Flight { get; init; } -> bool` — The fly-gate hook works (FlyAnywhere).
- `FlightPose { get; init; } -> bool` `0.2.56` — Character flight's look (`PlayerRules.FlightPose`; locomotion_animation) is in on this build: a flying character is...
- `FlightRangedWeapons { get; init; } -> bool` `0.2.56` — Ranged weapons work in character flight on this build (the ranged weapon's readiness test counts a flying character...
- `FlyAllowed { get; init; } -> ulong` — Fly-gate decisions turned to allowed.
- `FreeCrafting { get; init; } -> bool` — The recipe-payment hooks (FreeCrafting): crafts pay nothing inside the game's own transaction.
- `GlideChanged { get; init; } -> ulong` — Glider steps changed (sink, stamina, boost).
- `GlideDive { get; init; } -> bool` `1.0.0` — The hook behind a dive on a held forward (`GlideTurnRule.DiveOnHeldForward`) is available on this build.
- `GlideSteer { get; init; } -> bool` — The glider's pitch step (GlideSteer; actor_rotation).
- `GlideSteered { get; init; } -> ulong` — Glider pitch steps steered so far.
- `GlideTurn { get; init; } -> bool` `1.0.0` — The hook behind a glider's turn factors (`GlideTurnRule.Factor`, `GlideTurnRule.FactorWhileBack`) is available on...
- `Gliding { get; init; } -> bool` — The glider's hooks (UnlimitedGliding, GlideSink, GlideBoost).
- `KeptConsumables { get; init; } -> bool` — The two consume removals (KeepConsumables: fired arrows, thrown items, staff ammunition).
- `KeptFoodAndPotions { get; init; } -> bool` — The buff item's consume removal (KeepConsumables: food, drinks, potions, bandages).
- `MapReveal { get; init; } -> bool` — Game client: the fog of war's discover call (the creative menu's map reveal).
- `MineAnyHits { get; init; } -> ulong` `0.2.44` — Materials `PlayerRules.MineAnyMaterial` made a hit damage so far.
- `MineAnyMaterial { get; init; } -> bool` `0.2.44` — `PlayerRules.MineAnyMaterial` works on this build (inside `RulesStatus.Mining`'s terrain damage hook).
- `Mining { get; init; } -> bool` — The dig damage hook works (DigDamage).
- `NoClip { get; init; } -> bool` `0.2.2` — NoClip's hook on the character's collision step (NoClip; only ever on with `RulesStatus.CharacterFlight`).
- `NoGlider { get; init; } -> bool` `0.2.40` — The glider's eligibility check (`PlayerRules.NoGlider`; player_can_trigger_glider) is available on this build.
- `NoLandingRoll { get; init; } -> bool` `1.0.0` — The hooks behind `PlayerRules.NoLandingRoll` are available on this build.
- `Placement { get; init; } -> bool` — The build cursor's hook works (the placement rules).
- `Players { get; init; } -> int` — Server entities that have rules set.
- `RefundsScaled { get; init; } -> ulong` — Material lists scaled when dismantling and undoing.
- `ShroudHeld { get; init; } -> ulong` — Shroud timer steps held or recovered instead of draining.
- `ShroudTimer { get; init; } -> bool` — The Shroud timer's hook (FreezeShroudTimer, MinShroudTime).
- `ToolRadius { get; init; } -> bool` `0.2.44` — The terraforming link of the tool radius rules (`PlayerRules.DigRadius` and the others; TerraformImpact) is installed.
- `ToolsScaled { get; init; } -> ulong` `0.2.44` — Terraforming hits whose radius (and a dig's damage) a tool radius rule scaled so far.
- `ToolsSkipped { get; init; } -> ulong` `0.2.44` — Terraforming hits of a player with a tool radius rule left as the game's: their arguments did not read as the game's...
- `Updrafts { get; init; } -> bool` `1.0.0` — The hooks behind updrafts per flight (`PlayerRules.UpdraftsPerFlight`) are available on this build.
- `ZoneForced { get; init; } -> ulong` — Building-zone tests turned to "near a base".

## RuleZone `0.2.44` — A rule zone: an area and the rules that hold in it.
- `Altar { get; init; } -> EntityId` — A Flame Altar (as `Build.Bases` lists it): the zone is its build area, followed as it changes.
- `Center { get; init; } -> WorldPosition` — The centre of a sphere or a cylinder.
- `Exempt { get; init; } -> RuleExemptions` — Who the rules do not apply to (the host always).
- `Max { get; init; } -> WorldPosition` — The highest corner of a box (the top of a cylinder).
- `Min { get; init; } -> WorldPosition` — The lowest corner of a box (the bottom of a cylinder).
- `Name { get; init; } -> string` — The zone's name, as players and events see it (empty: the zone's key).
- `Persistent { get; init; } -> bool` — Kept with the world (default): there again after a restart.
- `Radius { get; init; } -> double` — The radius of a sphere or a cylinder, in metres (default 16).
- `RespawnFallback { get; init; } -> WorldPosition?` — `ZoneRules.NoRespawn`: where a player goes who has no earlier allowed respawn point; null: the respawn stays where...
- `Rules { get; init; } -> ZoneRules` — The rules that hold inside.
- `Shape { get; init; } -> ZoneShape` — The shape (default a box).
- `VisitorKinds { get; init; } -> InteractionKinds` — `ZoneRules.VisitorsOnly`: which hosts its interaction and item-move refusals cover (default all...

## RuleZoneInfo `0.2.44` — A rule zone as it stands.
- `Active { get; } -> bool` — True while it decides its area: its mod is loaded and its area is known (an altar's zone needs the altar).
- `DisplayName { get; } -> string` — Its name for players: `RuleZone.Name`, else the key.
- `Enforced { get; } -> ZoneRules` — The rules enforced now (a rule waits while its mechanism is being installed, or is off on this build).
- `Key { get; } -> string` — The key its mod gave it.
- `Max { get; } -> WorldPosition` — The highest corner of `RuleZoneInfo.Min`'s box.
- `Min { get; } -> WorldPosition` — The area now (an altar's build area as it is now): its box, or the box around its sphere or cylinder.
- `Order { get; } -> long` — Its place in the order zones were made (a larger number is newer: it wins a tie of the same size).
- `Owner { get; } -> string` — The id of the mod that set it.
- `Reason { get; } -> string` — Why it is not active, or which rules wait and why; empty when every rule holds.
- `Volume { get; } -> double` — Its volume in cubic metres: what "the smallest wins" compares.
- `Zone { get; } -> RuleZone` — The zone as set.

## RuleZoneRefusedEvent `0.2.44` — A rule zone stopped a player (Kiln's post, after the game refused it or Kiln moved the respawn): show "a rule stopped you".
- `Action { get; } -> GameplayActions` — The action kiln.gameplay refused (`GameplayActions.None` for a respawn).
- `MovedTo { get; } -> WorldPosition?` — `ZoneRules.NoRespawn`: where Kiln sent the player instead; null when it had nowhere to send them (no earlier allowed...
- `Player { get; } -> EntityId` — The player.
- `Position { get; } -> WorldPosition?` — Where (the build, the host, the respawn point); null when not known.
- `Rule { get; } -> ZoneRules` — The rule that stopped it: `ZoneRules.NoBuilding`, `ZoneRules.NoTerraforming`, `ZoneRules.VisitorsOnly` or...
- `Zone { get; } -> RuleZoneInfo` — The zone that decided there.

## RuleZoneResult `0.2.44` — The result of a `RuleZones` call.
- `Key { get; } -> string` — The zone's key.
- `Ok { get; } -> bool` — True when `RuleZoneResult.Status` is `RuleZoneStatus.Ok`.
- `Reason { get; } -> string?` — Why not, in words; null when `RuleZoneResult.Ok`.
- `Status { get; } -> RuleZoneStatus` — What happened.

## RuleZones `0.2.44` — Rule zones: areas with switchable rules (no building, no terraforming, no glider, no respawn, visitors only), exemptions by permission group, and one zone deciding...
- `static All { get; } -> IReadOnlyList<RuleZoneInfo>` — Every mod's zones, in the order they were made.
- `static At(WorldPosition position) -> RuleZoneInfo?` — The zone that decides at `position` (the smallest active zone there, ties to the newest); null: none.
- `static Available { get; } -> bool` — True when rule zones work here (`RuleZones.Capability`).
- `static AvailableRules { get; } -> ZoneRules` — The rules a zone can hold here: those none of whose capability rows is off (a rule whose mechanism is still being...
- `const Capability = "rules.zones" -> string` — The capability: zones are kept and decide their areas (kiln.gameplay's overlap-resolving zones are here).
- `static Get(string key) -> RuleZoneInfo?` — The calling mod's zone `key`; null when it has none.
- `static LastAllowedRespawn(EntityId player) -> WorldPosition?` — Where `player` last respawned with no zone refusing it (a `ZoneRules.NoRespawn` zone sends them there); null when...
- `static Remove(string key) -> RuleZoneResult` — Removes the calling mod's zone `key` (from the world's data too).
- `static RulesFor(EntityId player, WorldPosition position) -> ZoneRules` — The rules that apply to `player` at `position`: the deciding zone's rules, `ZoneRules.None` when the player is...
- `static Set(string key, RuleZone zone) -> RuleZoneResult` — Sets the calling mod's zone `key`, replacing the zone it had under that key (a replaced zone keeps its place in the...

## RuleZoneStatus `0.2.44` — What a `RuleZones` call did.
enum: Ok, NotFound, RuleUnavailable, NoAltar, TooMany, ModUnloaded `1.0.0`

## WaterRule — Water a player's containers get back (Kiln.Items' refill policies, on the player's inventories).
- `ChargesPerSecond { get; init; } -> double` — Charges per second of game time; `Infinity` (the default) keeps the containers full.
- `Items { get; init; } -> IReadOnlyList<string>?` — The items refilled: debug names (`Tool_T1_WateringCan`, a mod's `<mod>.<block>`) or ids (`0x8ec15337`).
- `static KeepFull(params string[] items) -> WaterRule` — A rule that keeps the containers full.
- `KeepsFull { get; } -> bool` — True when the water never runs out: `WaterRule.ChargesPerSecond` is infinite.
- `static Rate(double chargesPerSecond, params string[] items) -> WaterRule` — A rule that gives water back at a fixed rate.

## ZoneRules `0.2.44` — The rules a `RuleZone` holds, each a switch.
enum: None, NoBuilding, NoTerraforming, NoGlider, NoRespawn, VisitorsOnly
