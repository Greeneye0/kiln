# Combat (Kiln.Combat)

## ActionSpeed `0.2.28` — Per-player speed multipliers for melee, bow, tool, staff and wand actions.
- `static Available { get; } -> bool` — The sequence and graph scaling work in this game (server, host or joined client).
- `static Changed -> Action<ActionSpeedChanged>?` — An effective value changed (any side).
- `static Clear(EntityId player) -> void` — Removes all of this mod's values for one player.
- `static Clear(EntityId player, ActionKind kind) -> void` — Removes this mod's value for one player and kind (its default applies again).
- `static ClearCategory(EntityId player, WeaponCategory category) -> void` `0.2.37` — Removes this mod's value for one player and weapon class (its default of that class applies again).
- `static ClearCategoryDefault(WeaponCategory category) -> void` `0.2.37` — Removes this mod's default for one weapon class.
- `static ClearDefault(ActionKind kind) -> void` — Removes this mod's default for `kind`.
- `static ClearItem(ItemId item) -> void` `0.2.56` — Removes this mod's multiplier for one item.
- `static GameComboSpeedOf(EntityId player, ItemId weapon) -> GameComboSpeed?` `0.2.37` — How much the player's unlocked skill nodes speed up `weapon`'s light-attack combo in the game's own data (Heavy...
- `static GameComboSpeedWith(ItemId weapon, IEnumerable<uint> skillNodes) -> GameComboSpeed?` `0.2.37` — The same for any set of skill nodes (skill node ids, unlocked or not): what those nodes would do to the weapon's combo.
- `static Get(EntityId player, ActionKind kind) -> double` — The effective multiplier: every mod's value multiplied, clamped to [`ActionSpeed.Min`, `ActionSpeed.Max`].
- `static GetCategory(EntityId player, WeaponCategory category) -> double` `0.2.37` — The effective multiplier of one weapon class for a player: every mod's value multiplied, clamped.
- `static GetCategoryDefault(WeaponCategory category) -> double` `0.2.71` — The effective default multiplier of one weapon class: what `ActionSpeed.SetCategoryDefault` set, every mod's default...
- `static GetDefault(ActionKind kind) -> double` `0.2.71` — The effective default multiplier of `kind`: what `ActionSpeed.SetDefault` set, every mod's default multiplied and...
- `static GetEffective(EntityId player, ActionKind kind, WeaponCategory category) -> double` `0.2.37` — The multiplier an action of `kind` with an item of `category` runs at: the kind's effective multiplier times the...
- `static GetEffectiveForItem(EntityId player, ActionKind kind, ItemId item) -> double` `0.2.56` — The multiplier an action of `kind` with `item` runs at for a player: the kind's effective multiplier times the...
- `static GetItem(ItemId item) -> double` `0.2.56` — The effective factor of one item: every mod's value and the items registry's `attackSpeed` factor multiplied...
- `const Max = 10 -> double` — The largest effective multiplier.
- `const MeleeSamplingAbove = 2 -> double` — Kiln samples melee contacts between frames while a player's effective melee multiplier is above this.
- `const Min = 0.5 -> double` — The smallest effective multiplier.
- `static Set(EntityId player, ActionKind kind, double multiplier) -> void` — Sets this mod's multiplier for one player; it overrides this mod's default for that player.
- `static SetCategory(EntityId player, WeaponCategory category, double multiplier) -> void` `0.2.37` — Sets this mod's multiplier for one weapon class and one player; it overrides this mod's default of that class for...
- `static SetCategoryDefault(WeaponCategory category, double multiplier) -> void` `0.2.37` — Sets this mod's multiplier for one weapon class for every player, now and later joins.
- `static SetDefault(ActionKind kind, double multiplier) -> void` — Sets this mod's multiplier for `kind` for every player, now and later joins.
- `static SetItem(ItemId item, double multiplier) -> void` `0.2.56` — Sets this mod's multiplier for one item for every player, now and later joins.
- `static Status { get; } -> ActionSpeedStatus` — Which parts work here, with the reason for any that don't.
- `static WeaponCategories { get; } -> IReadOnlyList<WeaponCategory>` `0.2.37` — The game's weapon classes known here, in the game's order: read from the game's data with the item catalog (a server...
- `static WeaponCategoryOf(ItemId item) -> WeaponCategory?` `0.2.37` — The weapon class of an item (its weapon category in the game's data), or null when it has none or the classes are...

## ActionSpeedChanged `0.2.28` — An effective action speed changed (`ActionSpeed.Changed`).
- `ActionSpeedChanged()`
- `ActionSpeedChanged(EntityId Player, ActionKind Kind, double Multiplier)`
- `Kind { get; init; } -> ActionKind` — The action kind.
- `Multiplier { get; init; } -> double` — The new effective multiplier (every mod's value multiplied, clamped).
- `Player { get; init; } -> EntityId` — The player whose value changed.

## ActionSpeedStatus `0.2.28` — Which parts of `ActionSpeed` work in this game.
- `ActionSpeedStatus(bool Sequence, bool Graph, bool BowTiming, bool MeleeSampling, bool Prediction, string? Reason)`
- `BowTiming { get; init; } -> bool` — Bow charge and fire durations are scaled (staffs and wands: `ActionSpeedStatus.CastTiming`).
- `CastTiming { get; init; } -> bool` `0.2.56` — Staff and wand charge and fire durations are scaled (`ActionKind.Staff`, `ActionKind.Wand`; capability...
- `Graph { get; init; } -> bool` — The animation graph delta is scaled (visible and collision poses).
- `MeleeSampling { get; init; } -> bool` — Melee contacts are sampled between frames above `ActionSpeed.MeleeSamplingAbove`.
- `Prediction { get; init; } -> bool` — A joined client applies the rates to its own actor's prediction and presentation.
- `Reason { get; init; } -> string?` — Why a part is off, or null.
- `Sequence { get; init; } -> bool` — The action sequence clock is scaled (hit events, combos, recovery).
- `WeaponCategories { get; init; } -> bool` `0.2.37` — The game's weapon classes are known here, so class layers apply (`ActionSpeed.WeaponCategories`; since 0.2.0-dev.32.9).

## AttackCategories `0.2.56` — The kinds of attack a hit belongs to: the game's AttackCategoryMask, a bit per kind (most hits carry one).
enum: None, Melee, Ranged, Magic, Tool, Other, Area, SkillShot

## AttackCategoryNames `0.2.56` — Names of `AttackCategories` for players.
- `static DisplayName(this AttackCategories attacks) -> string` — The kinds as players read them, in English, never null or empty: "Melee", "Magic, Area", "None".

## AttackParriedEvent `1.0.0` — A player parried an attack: the attacker's swing was stopped.
- `Attacker { get; } -> EntityId` — Whose attack was parried.
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): who parried or whose attack it was.
- `IsPlayer { get; } -> bool` — True when a player parried.
- `Parrier { get; } -> EntityId` — Who parried.
- `Position { get; } -> WorldPosition` — Where the one who parried stands (metres).
- `StaminaDrain { get; } -> int` — The stamina drain the game's event names.
- `Step { get; } -> ulong` — The sim step the parry was reported for.

## AttributeFormula `0.2.56` — Makes a mod attribute's effective value: `i => i.Value + 0.01 * i.Get(GameAttributes.Strength)`.
- `Invoke(in AttributeFormulaInput input) -> double`

## AttributeFormulaInput `0.2.56` — What an `AttributeFormula` works from.
- `Attribute { get; } -> ModAttribute` — The attribute whose value is made.
- `Entity { get; } -> EntityId` — The entity the value is for.
- `Get(AttributeId attribute) -> double` — Another attribute of `AttributeFormulaInput.Entity`: a mod attribute's effective value, or one of the game's (its...
- `Value { get; } -> double` — This attribute's own slots: `clamp(Base x Multiplier + Adder, Min, Max)`, what gear, buffs, perks and skills gave it.

## AttributeIds — The game's attribute ids of one pair, read from its attribute resource when the first world starts.
- `AttributeIds()`
- `AttributeIds(GameAttribute Kind, uint CurrentId, uint MinId, uint MaxId, uint ComponentHash, bool GameClamp)`
- `ComponentHash { get; init; } -> uint` — FNV-1a of the component's type name (keen::ecs::Stamina is 0x92410664).
- `CurrentId { get; init; } -> uint` — The id of the current value (the one `Attributes.Set` writes).
- `GameClamp { get; init; } -> bool` — The game's own formula clamps the current value to [min, max] after every change.
- `Kind { get; init; } -> GameAttribute` — The pair.
- `MaxId { get; init; } -> uint` — The id of the maximum, 0 when the pair has none.
- `MinId { get; init; } -> uint` — The id of the minimum, 0 when the pair has none.

## AttributeReading — One attribute of an entity with its pair's current value and bounds.
- `AttributeReading()`
- `AttributeReading(uint Id, GameAttribute Kind, int Value, int Current, int? Min, int? Max, bool IsCurrent, uint CurrentId, uint MaxId)`
- `Current { get; init; } -> int` — The pair's current value.
- `CurrentId { get; init; } -> uint` — The pair's current-value id.
- `Fraction { get; } -> double` — Current / maximum, 0 without a positive maximum.
- `Id { get; init; } -> uint` — The attribute id asked for.
- `IsCurrent { get; init; } -> bool` — `Id` is the pair's current value, the one that can be set and added to.
- `Kind { get; init; } -> GameAttribute` — The pair it belongs to.
- `Max { get; init; } -> int?` — The pair's maximum, null when it has none.
- `MaxId { get; init; } -> uint` — The pair's maximum id, 0 when it has none.
- `Min { get; init; } -> int?` — The pair's minimum, null when it has none.
- `Value { get; init; } -> int` — The value of `Id` (for a current value: the same as `Current`).

## Attributes — Health, stamina, mana, body heat, oxygen and optional Shroud time on the server, by the game's attribute ids (`Attributes.Ids`: resolved from the game's attribute...
- `static Add(EntityId entity, GameAttribute attribute, int delta) -> int` — Adds `delta` (negative to spend) to the current value, clamped like Set.
- `static Add(EntityId entity, uint attributeId, int delta) -> int` — Add by the game's attribute id of a pair's current value.
- `static Available { get; } -> bool` — True when the five core pairs resolved (capability `combat.attributes`).
- `static BonusItems(EntityId entity) -> IReadOnlyList<ItemId>` `0.2.56` — The items whose mod attribute bonuses count for `entity` now: the game's 11 equipment impact slots in order (the...
- `static Define(string name, ModAttributeOptions? options = null) -> ModAttribute` `0.2.56` — Defines a mod attribute (or, for the same name, defines it again with new options: its ids and every value stay).
- `static FindMod(AttributeId id) -> ModAttribute?` `0.2.56` — The mod attribute with this id (its effective value's or one of its slots'); null when none.
- `static FindMod(string key) -> ModAttribute?` `0.2.56` — The mod attribute with this key (`"mymod:spell-echo"`); null when none.
- `static Get(EntityId entity, GameAttribute attribute) -> AttributeReading?` — The current value of a pair with its bounds, or null when the entity has no such attribute (a creature without mana...
- `static Get(EntityId entity, uint attributeId) -> AttributeReading?` — Any attribute of the resolved components by its id (current, minimum, maximum, recharge...), with its pair's current...
- `static HealingReceived { get; } -> ModAttribute` `0.2.56` — Kiln's own attribute for the healing an entity receives, `"kiln:healing-received"` (display name "Healing Received"...
- `static Ids(GameAttribute attribute) -> AttributeIds?` — The game's ids of a pair, or null before the first server world runs or when this build has no attribute resource...
- `static ItemBonuses(ItemId item) -> IReadOnlyList<ModAttributeBonus>` `0.2.56` — The mod attribute bonuses `item` carries (the items registry's and gear blocks', summed per attribute), in attribute...
- `static Mods { get; } -> IReadOnlyList<ModAttribute>` `0.2.56` — Every mod attribute of the mods loaded now, in the order they were defined (a mod that unloads takes its own out).
- `static ModValue(EntityId entity, AttributeId id) -> double?` `0.2.56` — The value of a mod attribute's id for `entity`, as `ModAttribute.Get` reads it (the effective value for its...
- `static RestoreShroudTime(PlayerInputSession collector, int seconds, ShroudTimeAreas areas = ShroudTimeAreas.Dangerous) -> ShroudTimeGain` `0.2.63` — In server Post, restore at most the missing whole seconds to this live player session.
- `static Set(EntityId entity, GameAttribute attribute, int value) -> int` — Sets the current value, clamped to the pair's [min, max].
- `static Set(EntityId entity, uint attributeId, int value) -> int` — Set by the game's attribute id of a pair's current value (see `Attributes.Ids`).
- `static ShroudTimeRestoreAvailable { get; } -> bool` `0.2.63` — True when checked restore is supported in this server world.
- `static TryAdd(EntityId entity, GameAttribute attribute, int delta, out AttributeReading result) -> bool` — Like `Attributes.Add`, false instead of throwing when the entity lacks the attribute or attributes are unavailable.
- `static TrySet(EntityId entity, GameAttribute attribute, int value, out AttributeReading result) -> bool` — Like `Attributes.Set`, false instead of throwing when the entity lacks the attribute or attributes are unavailable.

## Combat — Health, damage, healing, kills and god mode on the server world, through the engine's own paths: health writes go through the attribute system (the game copies Health...
- `static AddHealingReceived(EntityId entity, double share) -> IDisposable` `0.2.56` — Changes the healing `entity` receives by `share`: 0.25 is a quarter more, -0.5 half, -1 none.
- `static Available { get; } -> bool` — True when health access works on this build and a server world runs.
- `static BodyMaterial(EntityId player) -> HitMaterial?` `1.0.0` — What a player's body is made of when something hits it, as the game holds it at this moment: plate, chain mail...
- `static Damage(EntityId target, int amount, EntityId attacker = default(EntityId), DamageOptions? options = null) -> Task<HitResult>` — Deals `amount` damage to `target` as an engine hit from `attacker` (kill credit and XP go to the attacker when it is...
- `static DamageOfKind(EntityId target, int amount, DamageType kind, EntityId attacker = default(EntityId), DamageOptions? options = null) -> Task<HitResult>` `0.2.71` — Deals `amount` damage of kind `kind` to `target` as the game's own hit from `attacker`: the target's resistances to...
- `static GetHealth(EntityId entity) -> Health?` — The entity's health, or null when it has none (props without Health, unknown ids).
- `static GetMaxHealth(EntityId entity) -> MaxHealthResult` `0.2.39` — The entity's maximum health with Kiln's raise of it (`MaxHealthResult.Natural`, `MaxHealthResult.Bonus`, the targets).
- `static Heal(EntityId entity, int amount) -> int` — Heals up to max, silently (no HitEvent).
- `static HealingReceivedOf(EntityId entity) -> double` `0.2.56` — The multiplier the heals `entity` receives get now: 1 + the sum of its healing-received shares...
- `static HitsAvailable { get; } -> bool` — True when Damage/Kill (the engine hit path) work.
- `static IsInvulnerable(EntityId entity) -> bool` — Kiln god mode is on for the entity (`Combat.SetInvulnerable`, any mod).
- `static IsSheltered(EntityId entity) -> bool` `0.2.34` — The player is sheltered now (`Combat.Shelter`, any mod).
- `static Kill(EntityId target, EntityId attacker = default(EntityId), DamageOptions? options = null) -> Task<HitResult>` — Kills `target` with a hit of exactly its current health (a killing blow; kill credit for `attacker`).
- `static OnCost(CostHandler handler, int priority = 0) -> IDisposable` `0.2.56` — Runs `handler` on every usage cost the game reads (stamina, mana, fuel, special ability) for an action: it may...
- `static OnDamageCalculated(DamageCalculationHandler handler, int priority = 0) -> IDisposable` `0.2.37` — Runs `handler` once for every hit that lands, with the parts the game's damage computation built it from...
- `static OnRegen(RegenHandler handler, int priority = 0) -> IDisposable` `0.2.56` — Runs `handler` on every regeneration step of health, stamina, mana and body heat: it may change the...
- `static OnRelease(ReleaseHandler handler, int priority = 0) -> IDisposable` `0.2.56` — Runs `handler` once for every spawn event of a shot that fires (a bow's arrow, a wand's bolt, a staff's spell, a...
- `static RaiseMaxHealth(EntityId entity, int atLeast) -> MaxHealthResult` `0.2.39` — Raises `entity`'s maximum health to at least `atLeast`, server side, through the game's own max-health modifier (the...
- `static ReleaseMaxHealth(EntityId entity) -> MaxHealthResult` `0.2.39` — Ends the calling mod's `Combat.RaiseMaxHealth` or `Combat.SetMaxHealth` of `entity`: its maximum goes to another...
- `static SetHealth(EntityId entity, int value) -> int` — Sets current health (clamped to 0..max) silently.
- `static SetInvulnerable(EntityId entity, bool on = true) -> void` — God mode for one entity (players too): damage hits on it are dropped before they apply (no reaction either), and...
- `static SetMaxHealth(EntityId entity, int maximum) -> MaxHealthResult` `0.2.74` — Sets `entity`'s maximum health to `maximum`, higher or lower than its own, server side and through the same game...
- `static Shelter(EntityId player) -> IDisposable` `0.2.34` — Makes a player no one's target until the returned handle is disposed: no hit of a creature that is not on the...
- `static Status { get; } -> CombatStatus?` — kiln.combat's state and counters, or null when it is not loaded.
- `static TryGetHealth(EntityId entity, out Health health) -> bool` — The entity's health; false when it has none.

## CombatChangedEvent `0.2.2` — A mod changed an entity through Kiln.Combat without a hit or a heal: its health set (`Combat.SetHealth`), its god mode (`Combat.SetInvulnerable`) or an attribute's...
- `After { get; } -> int` — The value after.
- `Before { get; } -> int` — The value before (health points, the attribute's current value, 1/0 for god mode on/off).
- `Entity { get; } -> EntityId` — The entity.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`.
- `Origin { get; } -> string` — The id of the mod that made the change ("" when Kiln made it for no mod).
- `What { get; } -> string` — What changed: `Health`, `Invulnerable`, or `Attribute.<name>` (`Attribute.Stamina`; `Attribute.0x...` for an id...

## CombatOrigin — Where a hit or a death came from.
enum: Game, Kiln, Other

## CombatStatus — Counters of kiln.combat (diagnostics).
- `CombatStatus(bool Health, bool Hits, bool Deaths, bool Holding, uint Interest, ulong HitsSeen, ulong HitsHeld, ulong HitsReleased, ulong HitsCanceled, ulong HitsModified, ulong KilnHits, ulong GodBlocked, ulong GodRestored, ulong DeathsSeen, ulong EventsDelivered, uint Invulnerable, ulong GameDiedEvents, ulong HitsDeferred, ulong DropsSeen, ulong DropsCanceled, ulong RepeatHits)`
- `AttributeHeals { get; init; } -> bool` — changeAttributeValue health gains reach `EntityHealEvent`.
- `AttributeHealsCorrected { get; init; } -> ulong` — Direct health gains that a handler canceled or changed, so Kiln corrected the health.
- `AttributeHealsSeen { get; init; } -> ulong` — Direct health gains (`changeAttributeValue`: potions, food, skills) kiln.combat saw.
- `Blocks { get; init; } -> bool` `1.0.0` — The hits a guard takes are read on this build: `HitBlockedEvent` is posted (capability `combat.blocks`, since Kiln 1.0).
- `Deaths { get; init; } -> bool` — Death events work on this build.
- `DeathsSeen { get; init; } -> ulong` — Deaths that kiln.combat reported.
- `DropsCanceled { get; init; } -> ulong` — Loot containers that handlers canceled (they are destroyed).
- `DropsSeen { get; init; } -> ulong` — Loot containers seen at corpses.
- `EventsDelivered { get; init; } -> ulong` — Events delivered to the listener.
- `Falls { get; init; } -> bool` — Fall damage is intercepted on this build (`EntityFallEvent`).
- `FallsCanceled { get; init; } -> ulong` — Fall damage events that handlers canceled.
- `FallsModified { get; init; } -> ulong` — Fall damage events whose damage a handler changed.
- `FallsSeen { get; init; } -> ulong` — Fall damage events kiln.combat saw (see `EntityFallEvent`).
- `GameDiedEvents { get; init; } -> ulong` — The game's own entity-died events kiln.combat read.
- `GodBlocked { get; init; } -> ulong` — Hits dropped because the target was invulnerable.
- `GodRestored { get; init; } -> ulong` — Other health losses that god mode took back.
- `Health { get; init; } -> bool` — Health reads and writes work on this build.
- `Hits { get; init; } -> bool` — Damage and kill hits and the hit hooks work on this build.
- `HitsCanceled { get; init; } -> ulong` — Held hits that handlers canceled.
- `HitsDeferred { get; init; } -> ulong` — Damage hits moved to a later step (the engine applies at most 4 impacts per target per step).
- `HitsHeld { get; init; } -> ulong` — Hits held for one step for the listener.
- `HitsModified { get; init; } -> ulong` — Held hits whose amount a handler changed.
- `HitsReleased { get; init; } -> ulong` — Held hits let go to apply.
- `HitsSeen { get; init; } -> ulong` — Hits the engine produced that kiln.combat saw.
- `Holding { get; init; } -> bool` — Hits are being held for the listener right now (see `EntityHurtEvent`).
- `Interest { get; init; } -> uint` — The mask of event kinds the listener asked for.
- `Invulnerable { get; init; } -> uint` — How many entities are in god mode now.
- `KilnHits { get; init; } -> ulong` — Hits from `Combat.Damage` and `Combat.Kill` that were applied (a hit of `Combat.DamageOfKind` is a game hit, not...
- `KnockbacksModified { get; init; } -> ulong` — Push-back and hit-reaction events that a handler changed or canceled.
- `KnockbacksSeen { get; init; } -> ulong` — Push-back and hit-reaction events kiln.combat saw (see `EntityKnockbackEvent`).
- `Parries { get; init; } -> bool` `1.0.0` — The game's parries are read on this build: `AttackParriedEvent` is posted (capability `combat.parries`, since Kiln 1.0).
- `RegenCanceled { get; init; } -> ulong` — Natural regeneration events that handlers canceled.
- `Regeneration { get; init; } -> bool` — Natural regeneration reaches `EntityHealEvent`.
- `RegenSeen { get; init; } -> ulong` — Natural regeneration events kiln.combat saw (see `EntityHealEvent`).
- `RepeatHits { get; init; } -> ulong` — Held hits not reported because they repeat an impact on a target that the engine skips.
- `Revives { get; init; } -> bool` `0.2.71` — The game's revives are read on this build: `PlayerRevivedEvent` and `PlayerGaveUpEvent` are posted (since...

## ComboHandover `1.0.0` — Per-player multiplier on the time until the next swing of a combo may start (`keen::actor::SetActionOportunity.followUpTime` written into...
- `static Available { get; } -> bool` — Combo hand-over scaling works in this game (server, host or joined client).
- `static Changed -> Action<ComboHandoverChanged>?` — An effective player-layer combo hand-over factor changed (any side).
- `static Clear(EntityId player, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) -> void` — Removes this mod's values for one player and `triggers` (player, category and defaults restored).
- `static ClearCategory(EntityId player, WeaponCategory category, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) -> void` — Removes this mod's factor for one player and one weapon category.
- `static ClearCategoryDefault(WeaponCategory category, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) -> void` — Removes this mod's default factor for one weapon category.
- `static ClearDefault(ComboHandoverTrigger triggers = ComboHandoverTrigger.All) -> void` — Removes this mod's default factor for `triggers`.
- `static ClearItem(ItemId item, ComboHandoverTrigger triggers = ComboHandoverTrigger.All) -> void` — Removes this mod's factor for one item.
- `static Get(EntityId player, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective player-layer factor for one player and single trigger bucket (every mod's value multiplied; `1.0` when...
- `static GetCategory(EntityId player, WeaponCategory category, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective weapon-category factor for one player and single trigger bucket (`1.0` when none).
- `static GetCategoryDefault(WeaponCategory category, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective default factor of one weapon category for a single trigger bucket (`1.0` when none).
- `static GetDefault(ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective default factor for a single trigger bucket (every mod's default multiplied; `1.0` when none).
- `static GetEffective(EntityId player, WeaponCategory category, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective factor applied to a combo hand-over of `trigger` with a weapon of `category`: player factor times...
- `static GetEffectiveForItem(EntityId player, ItemId item, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective factor applied to a combo hand-over of `trigger` with `item`: player factor times the item's...
- `static GetItem(ItemId item, ComboHandoverTrigger trigger = ComboHandoverTrigger.Primary) -> double` — The effective item-layer factor for one item and single trigger bucket (`1.0` when none).
- `static Set(EntityId player, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) -> void` — Sets this mod's factor for one player; overrides this mod's default for that player.
- `static SetCategory(EntityId player, WeaponCategory category, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) -> void` — Sets this mod's factor for one player and one weapon category.
- `static SetCategoryDefault(WeaponCategory category, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) -> void` — Sets this mod's default factor for one weapon category for every player.
- `static SetDefault(double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) -> void` — Sets this mod's default factor for every player, now and later joins.
- `static SetItem(ItemId item, double factor, ComboHandoverTrigger triggers = ComboHandoverTrigger.Attacks) -> void` — Sets this mod's factor for one item for every player.
- `static Status { get; } -> ComboHandoverStatus` — Which parts work here, with the reason for any that don't.

## ComboHandoverChanged `1.0.0` — An effective combo hand-over factor changed (`ComboHandover.Changed`).
- `ComboHandoverChanged()`
- `ComboHandoverChanged(EntityId Player, ComboHandoverTrigger Trigger, double Factor)`
- `Factor { get; init; } -> double` — The new effective player-layer factor (every mod's value multiplied).
- `Player { get; init; } -> EntityId` — The player whose factor changed.
- `Trigger { get; init; } -> ComboHandoverTrigger` — The single trigger bucket whose factor changed.

## ComboHandoverStatus `1.0.0` — Which parts of `ComboHandover` work in this game (capability `combat.combo_handover`).
- `ComboHandoverStatus(bool Authority, bool Prediction, bool WeaponCategories, string? Reason)`
- `Authority { get; init; } -> bool` — The server world (dedicated server or host) scales `FollowUp.localExecutionTime`.
- `Prediction { get; init; } -> bool` — A joined client applies the server's factors to its own player's prediction.
- `Reason { get; init; } -> string?` — Why a part is off, or null.
- `WeaponCategories { get; init; } -> bool` — The game's weapon categories are known here, so category layers apply.

## ComboHandoverTrigger `1.0.0` — Which follow-up triggers of a combo (`keen::actor::SetActionOportunity.triggeredBy`) a `ComboHandover` factor applies to.
enum: None, Primary, Heavy, Special, Other, All, Attacks

## CostEvent `0.2.56` — One usage cost as the game reads it (`Combat.OnCost`): who pays, from which pool, the game's amount, and the `CostEvent.Amount` the game pays or checks.
- `Amount { get; set; } -> int` — What the game pays or checks: starts at `CostEvent.GameAmount`, or at what the handler before this one left.
- `ConfigId { get; } -> uint` — The game's config id of the cost (the impactValues entry: ManaCost 0xaf236ece, StaminaCost 0x727d7f78, ...): what...
- `Entity { get; } -> EntityId` — Who pays: the payer's entity on a payment; on a check, the player whose pools the game checks (among the world's...
- `GameAmount { get; } -> int` — What the game read, in its own unit (whole points; ManaCost already times ManaCostMod).
- `HasItem { get; } -> bool` — True when `CostEvent.Item` names the cost item.
- `IsPayment { get; } -> bool` — True on a payment the handlers decide: the pool is lowered by `CostEvent.Amount` right after.
- `Item { get; } -> ItemId` — The cost item on a payment the handlers decide (`CostEvent.IsPayment`: the spell a staff casts, the wand, an...
- `Resource { get; } -> CostResource` — The pool the cost takes from.

## CostHandler `0.2.56` — A handler of `Combat.OnCost`: reads one usage cost the game is about to pay or check and may change its `CostEvent.Amount`.
- `Invoke(ref CostEvent cost) -> void`

## CostResource `0.2.56` — Which pool a usage cost takes from (`CostEvent.Resource`).
enum: Other, Stamina, Mana, Fuel, FuelCharges, SpecialAbility

## CostResources `0.2.56` — The `CostResource` values and their names.
Extension members (C# 14): call them on the receiver (`CostResource.X`), not on `CostResources`.
- `static All { get; } -> IReadOnlyList<CostResource>` — Every cost resource.
- `CostResource.DisplayName { get; } -> string`
- `static DisplayNameOf(CostResource resource) -> string` — The resource's readable name ("Stamina", "Mana", "Special ability"); never null: a value outside the enum reads...

## CreatureAttackSpeed `0.2.61` — Scales a creature's arsenal attack sequences.
- `static Available { get; } -> bool` — Creature attacks can be scaled in this process now: the authority's part is there (capability `combat.creature_speed`).
- `static Clear(EntityRef creature) -> void` — Removes this mod's multiplier for the creature (the other mods' stay).
- `static DisplayName { get; } -> string` — A readable name for this feature (logs, menus).
- `static Get(EntityRef creature) -> double` — The creature's effective multiplier now: every mod's value for its current body multiplied (1.0 when there is none...
- `static PresentationAvailable { get; } -> bool` — Whether this game client plays scaled creature attacks at their rate (`combat.creature_speed.client`): a host its...
- `static Reason { get; } -> string?` — Why `CreatureAttackSpeed.Available` or `CreatureAttackSpeed.PresentationAvailable` is false, or null when both parts...
- `static Set(EntityRef creature, double multiplier) -> void` — Sets this mod's multiplier for the creature's attacks; it replaces this mod's earlier value for the same creature.

## DamageAmounts `0.2.37` — Read-only whole health points per damage type, after mitigation and handler edits.
- `this[DamageType type] { get; } -> int` — Points of one type; 0 for a value outside the enum.
- `Total { get; } -> int` — The sum of all types and `DamageAmounts.Unattributed`; exactly the current amount, or 0 when canceled.
- `Unattributed { get; } -> int` — Points without known type proportions (Kiln true damage, an older runtime, or a zero engine vector changed to a...

## DamageCalculation `0.2.37` — One hit at the end of the game's damage computation (`Combat.OnDamageCalculated`): every part the game built it from, and the two things a handler may change...
- `Ammunition { get; } -> ItemId` `0.2.56` — The ammunition the hit came from: the arrow of a bow shot, the spell of a staff's cast (the item that says the element).
- `Amount { get; set; } -> int` — The health points the hit changes, positive: damage, or health restored for a healing hit.
- `AttackCategoryMask { get; } -> uint` — The game's attack category mask after its own adjustments: bit n is the game's AttackCategory n (Melee 0, Ranged 1...
- `Attacker { get; } -> EntityId` — The hit's root attacker: the player behind a swing, a projectile or a spell's zone; the creature for a creature's...
- `AttackMod { get; } -> float` — The call's AttackMod: a melee combo's factor (a hammer's x1 / x1.3 / x2 over its three hits, a greatsword's x1 / x1...
- `BackstabBonus(DamageType type) -> float` — The backstab bonus (DamageModBackstab), or a visceral attack's sneak or merciless bonus, on one type...
- `Base { get; } -> DamageVector` — Raw x `DamageCalculation.StatScale` x `DamageCalculation.WeaponScale` x `DamageCalculation.AttackMod`: the part a...
- `Bonus(DamageType type) -> float` — The percent bonuses the game added on one type, together: (`DamageCalculation.Hit` - `DamageCalculation.Base`) /...
- `Crit { get; set; } -> bool` — The hit's critical flag (what clients show as a critical number).
- `CritChance { get; } -> float` — What the game compared its crit roll with: CritChance plus the attack category's and the soaked target's adders...
- `CritFactor { get; } -> float` — The attacker's critical damage factor (CritDamageMod, plus CritDamageMod_Vs_Soaked on a soaked target).
- `DamageByType { get; } -> DamageAmounts` — Whole points per type for the current `DamageCalculation.Amount`, using `DamageCalculation.Final`'s post-mitigation...
- `Final { get; } -> DamageVector` — The engine's fractional post-armour values, before handlers and the block/immune/visceral overrides.
- `GameAmount { get; } -> int` — What the hit applies when no handler changes it (positive): the sum of `DamageCalculation.Final`, 0 when the target...
- `GameCrit { get; } -> bool` — The game's crit: its roll landed and changed a type the target does not negate.
- `HasPreTarget { get; } -> bool` — `DamageCalculation.PreTarget` was read (false only when Kiln's links went in during this very hit: then it equals...
- `HasRaw { get; } -> bool` — `DamageCalculation.Raw` and `DamageCalculation.AttackMod` were read (false only when Kiln's links went in during...
- `HealthChange { get; set; } -> int` — The health change itself, as the game counts it: negative for damage, positive for healing.
- `static HealthChangeOf(DamageVector values) -> int` — The game's sum of a vector: |Healing| - `DamageVector.Damage`, rounded half away from zero (negative for damage), as...
- `Hit { get; } -> DamageVector` — Base plus every percent bonus: the ordinary hit before the crit and the target.
- `HitAmount { get; } -> int` — The game's amount of `DamageCalculation.Hit`: the ordinary hit before crit and target (positive).
- `ImpactId { get; } -> uint` — The game's impact instance: one swing, projectile or zone.
- `IsBackstab { get; } -> bool` — A hit from behind: the game added its backstab bonus (DamageModBackstab, `DamageCalculation.BackstabBonus`) into...
- `IsBlocked { get; } -> bool` — The target blocked the hit: the game applies no health change (`DamageCalculation.GameAmount` 0); the target pays...
- `IsHealing { get; } -> bool` — A healing hit: `DamageCalculation.Amount` is health restored.
- `IsPlayerAttacker { get; } -> bool` — The root attacker is a player.
- `IsVisceral { get; } -> bool` — A visceral attack: the game added its sneak or merciless bonus (DamageModSneak, DamageModMerciless...
- `PreTarget { get; } -> DamageVector` — Hit plus the crit increment (when `DamageCalculation.GameCrit`) and the backstab, sneak or merciless increment: what...
- `ProgramId { get; } -> uint` — The Impact program that made the hit (FNV-1a-32 of its GUID).
- `Raw { get; } -> DamageVector` — The call's damage config: the weapon's or spell's power times its type distribution.
- `RawAmount { get; } -> int` — The game's amount of `DamageCalculation.Raw` (health points, positive).
- `Source { get; } -> EntityId` `0.2.56` — The hit's direct source: the swing's impact entity, the arrow or spell projectile, the explosion or zone it spawned...
- `StatScale { get; } -> float` — 1 + the hit's damage-scale attribute (Strength, Intelligence, ...) times the balancing table's damage per point; 1...
- `Susceptible { get; } -> DamageVector` — PreTarget times the target's damage susceptibility per type.
- `Target { get; } -> EntityId` — The entity hit.
- `TargetFactor(DamageType type) -> float` — What the target did to one type: `DamageCalculation.Final` / `DamageCalculation.PreTarget` (its susceptibility and...
- `TargetImmune { get; } -> bool` — The game makes the target immune to this hit: it takes 0 whatever `DamageCalculation.Amount` says.
- `Weapon { get; } -> ItemId` `0.2.56` — The item the hit came from, as the game made `DamageCalculation.Source`: the held weapon of a melee swing, the bow...
- `WeaponScale { get; } -> float` — The attacker's attribute the hit's weapon category names; 1 without.

## DamageCalculationHandler `0.2.37` — A handler of `Combat.OnDamageCalculated`: reads the parts of one hit and may change its `DamageCalculation.Amount` and `DamageCalculation.Crit`.
- `Invoke(ref DamageCalculation hit) -> void`

## DamageOptions — Options for `Combat.Damage`; a hit with a damage kind (`Combat.DamageOfKind`) takes only `DamageOptions.Reaction`, `DamageOptions.PushBack`, `DamageOptions.Blockable`...
- `Aggro { get; init; } -> float` — Threat for enemy AI (the game's own hits use about 1).
- `AsGameHit { get; init; } -> bool` — Treat the hit like one the engine produced: no synchronous `EntityHurtEvent`; it is held and reported in the next...
- `Blockable { get; init; } -> bool?` `0.2.77` — Whether a guard counts against a hit of a damage kind (`Combat.DamageOfKind`), since 0.2.0-dev.33.31.
- `BlockFrom { get; init; } -> WorldPosition?` `0.2.77` — The place a blockable hit comes from, when that is not where the attacker stands (a tail coming over the head), or...
- `static readonly Default -> DamageOptions` — Options with every setting at its default.
- `ForceInterrupt { get; init; } -> bool` — The hit interrupts the target's current action.
- `NoCredit { get; init; } -> bool` — Clears the target's credit before the hit.
- `PushBack { get; init; } -> byte` — Push-back force 0..255.
- `Reaction { get; init; } -> HitReaction` — Stagger of the target (none by default).
- `Silent { get; init; } -> bool` — No HitEvent: health changes, but no reaction, no damage number for clients, no kill credit for this hit (a player...
- `Source { get; init; } -> EntityId` — The direct source entity (weapon, projectile); default: the attacker.

## DamageType `0.2.37` — The game's damage types, in the order of its DamageSetup (and of `DamageVector`).
enum: Cut, Pierce, Blunt, Fire, Ice, Fog, Lightning, Healing, Poison, Wood, Stone, Metal, Explosion

## DamageTypes `0.2.37` — The `DamageType` values and their names.
- `static All { get; } -> IReadOnlyList<DamageType>` — Every damage type, in the game's order.
- `const Count = 13 -> int` — How many damage types the game has (13).
- `static DisplayNameOf(DamageType type) -> string` — The type's readable name ("Cut", "Fire", "Lightning"); never null: a value outside the enum reads "Damage type n".

## DamageVector `0.2.37` — One value per `DamageType`: one stage of a hit's computation in `DamageCalculation`.
- `DamageVector()` — A vector from 13 values in the game's type order (missing values are 0, extra ones are ignored).
- `DamageVector(ReadOnlySpan<float> values)` — A vector from 13 values in the game's type order (missing values are 0, extra ones are ignored).
- `Blunt { get; } -> float` — The value of `DamageType.Blunt`.
- `Cut { get; } -> float` — The value of `DamageType.Cut`.
- `Damage { get; } -> float` — The sum of every type but `DamageType.Healing`: what the game subtracts from health.
- `Explosion { get; } -> float` — The value of `DamageType.Explosion`.
- `Fire { get; } -> float` — The value of `DamageType.Fire`.
- `Fog { get; } -> float` — The value of `DamageType.Fog`.
- `Healing { get; } -> float` — The value of `DamageType.Healing`.
- `Ice { get; } -> float` — The value of `DamageType.Ice`.
- `Lightning { get; } -> float` — The value of `DamageType.Lightning`.
- `Metal { get; } -> float` — The value of `DamageType.Metal`.
- `Pierce { get; } -> float` — The value of `DamageType.Pierce`.
- `Poison { get; } -> float` — The value of `DamageType.Poison`.
- `Stone { get; } -> float` — The value of `DamageType.Stone`.
- `this[DamageType type] { get; } -> float` — The value of one type (0 for a value outside the enum).
- `Wood { get; } -> float` — The value of `DamageType.Wood`.

## EntityDamagedEvent — A hit changed an entity's health (after the fact; observe only).
- `Amount { get; } -> int` — Health lost (positive) or gained (negative).
- `AttackCategory { get; } -> byte` `0.2.56` — The engine's attack category of the hit, as the raw number the game uses: its AttackCategoryMask, the same byte as...
- `Attacker { get; } -> EntityId` — The root attacker (the player for player hits, the creature for creature hits); None if unknown.
- `Attacks { get; } -> AttackCategories` `0.2.56` — The kinds of attack the hit belongs to: melee, ranged (a bow, a thrown weapon) or magic (a staff, a wand, a spell)...
- `DamageByType { get; } -> DamageAmounts` `0.2.51` — Read-only whole damage points per type, scaled from post-armour proportions to actual health lost...
- `Flags { get; } -> HitFlags` — The engine's hit flags of the hit.
- `HealthAfter { get; } -> int` — The target's health after the hit.
- `HealthBefore { get; } -> int` — The target's health before the hit.
- `HealthMax { get; } -> int` — The target's maximum health.
- `HitShapeDamageFactor { get; } -> float` `0.2.80` — Damage factor configured on the custom hit shape that received the hit, or `1` when none.
- `HitShapeName { get; } -> string?` `0.2.80` — Name of the custom hit shape that received the hit, or `null` when the hit did not land on a named custom hit shape.
- `ImpactId { get; } -> uint` `0.2.51` — The engine's impact instance id (one swing or projectile); 0 when none.
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the target, the attacker or the source.
- `IsPlayer { get; } -> bool` — True when the target is a player.
- `IsWeakSpot { get; } -> bool` `0.2.56` — This event is a weak spot's (or another body part's) own: `EntityDamagedEvent.Target` is the part that was hit and...
- `KillingBlow { get; } -> bool` — This hit took the target from above 0 to 0 or below.
- `Origin { get; } -> CombatOrigin` — Where the hit came from: the engine or a `Combat` call.
- `OwnerPlayer { get; } -> EntityId` `0.2.51` — Player entity responsible for the hit (`EntityDamagedEvent.Attacker` when it is a player, or a resolved summon...
- `Position { get; } -> WorldPosition` — The hit point (metres).
- `ProgramId { get; } -> uint` `0.2.51` — Program hash for the engine damage calculation call when `kiln.combat.damage` is active; 0 for Kiln true damage or...
- `PushBack { get; } -> int` — The push-back force the hit applied with (after `EntityKnockbackEvent` handlers).
- `Reaction { get; } -> HitReaction` — The hit reaction the hit applied with (after `EntityKnockbackEvent` handlers).
- `RootTarget { get; } -> EntityId` `0.2.56` — The creature the hit belongs to: the root of the weak spot or body part that was hit, `EntityDamagedEvent.Target`...
- `Source { get; } -> EntityId` — The direct source: weapon, projectile, spell or the attacker itself.
- `SourceMaterial { get; } -> HitMaterial?` `0.2.74` — What hit: the material of the weapon, claw or arrow (`PendingHitEvent.SourceMaterial`); null when not known.
- `Step { get; } -> ulong` — The sim step the hit was reported for.
- `Target { get; } -> EntityId` — The entity whose health changed: the creature, or for a hit on a weak spot with health of its own, the weak spot in...
- `TargetMaterial { get; } -> HitMaterial?` `0.2.74` — What was hit, as the game sees it: `if (e.TargetMaterial?.IsArmour == true) // sparks, else dust`.

## EntityDeathEvent — An entity died (Forge: LivingDeathEvent; here observe only): the game's EntityDiedEvent, posted in the Pre after the game's death program ran.
- `Flags { get; } -> HitFlags` — Flags of the killing blow (KillingBlow is always set when there was one).
- `Health { get; } -> int` — The victim's health when the death was reported.
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the victim, the killer or the source.
- `IsPlayer { get; } -> bool` — True when the victim is a player.
- `Killer { get; } -> EntityId` — Root attacker of the killing blow (a player, a creature) when the death came from a hit Kiln saw; None for deaths...
- `Origin { get; } -> CombatOrigin` — Game/Kiln: the killing blow was a hit of that origin; Other: no hit.
- `Position { get; } -> WorldPosition` — Where the victim was when the death was reported (metres).
- `Source { get; } -> EntityId` — The killing blow's direct source (weapon, projectile).
- `Step { get; } -> ulong` — The sim step the death was reported for.
- `Victim { get; } -> EntityId` — The entity that died.

## EntityDropsEvent — A loot container appeared at a corpse (Forge: LivingDropsEvent, one event per container): an entity of a LootContainer_* template with the game's DestroyOnLoot tag...
- `Container { get; } -> EntityId` — The loot container entity (may equal `EntityDropsEvent.Victim` when the corpse itself became loot).
- `Filled { get; } -> bool` `0.2.56` — The container has filled its items already: it filled when it appeared (it does not wait for a player), or a player...
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the victim, the container or the killer.
- `Killer { get; } -> EntityId` — The root attacker of the killing blow when Kiln saw one; None otherwise.
- `LootLevel { get; set; } -> int` `0.2.56` — The container's level (its Level), 0 when it has none: the item level of its drop-table items, and the level its...
- `LootNode { get; set; } -> uint` `0.2.56` — The scene loot node the container rolls with (a `LootContainerId`), 0 when it has none: the place whose random-loot...
- `LootTier { get; set; } -> int` `0.2.56` — The tier (1 to `EntityDropsEvent.LootTiers`) the container's loot node picks, 0 when it picks none (or the label...
- `LootTiers { get; } -> int` `0.2.56` — How many tiers the container's drop table has: its groups that drop only where the loot node's table carries one of...
- `Position { get; } -> WorldPosition` — Where the container is (metres).
- `Step { get; } -> ulong` — The sim step the container was reported for.
- `Victim { get; } -> EntityId` — The entity whose death produced the container.

## EntityDyingEvent `0.2.4` — An entity's health reached 0 or less and the game is about to let it die: a handler may `CancelableEvent.Cancel` to keep it alive with...
- `EntityDyingEvent(DecisionId id, EventEntityKey key, int health, int maximumHealth)` — Makes the event (Kiln posts it; a mod has no reason to).
- `Entity { get; } -> EntityId` — The dying entity.
- `Health { get; } -> int` — Its health, read in this Pre (0 or less).
- `Id { get; } -> DecisionId` — The decision; the same id is on its `DecisionCompletedEvent`.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`.
- `Key { get; } -> EventEntityKey` — Which life of the entity id is dying.
- `MaximumHealth { get; } -> int` — Its maximum health, read in this Pre (0 when it could not be read).
- `SurvivalHealth { get; set; } -> int` — The health a canceled death leaves the entity with: positive, 1 by default, clamped to the entity's maximum when it...

## EntityFallEvent — An entity is about to take fall damage (Forge: LivingFallEvent).
- `Damage { get; set; } -> int` — Health points the fall takes.
- `DamageFraction { get; } -> float` — The game's damage as a fraction of max health (1 = lethal from full health).
- `Distance { get; } -> float` — Metres fallen (the game's detected fall distance).
- `Entity { get; } -> EntityId` — The entity that fell.
- `HealthBefore { get; } -> int` — The entity's health when the event was built.
- `HealthMax { get; } -> int` — The entity's maximum health when the event was built.
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the entity that fell.
- `IsPlayer { get; } -> bool` — True when the entity is a player.
- `Lethal { get; } -> bool` — The original damage would kill.
- `OriginalDamage { get; } -> int` — The damage the game computed, before any handler changed `EntityFallEvent.Damage`.
- `Position { get; } -> WorldPosition` — Where the entity is (metres).
- `Step { get; } -> ulong` — The sim step the fall was reported for.

## EntityHealEvent — An entity is about to be healed (Forge: LivingHealEvent): healing hits (spells), natural regeneration, effects that add health directly (potions, food), and...
- `Cause { get; } -> HealCause` — What heals the entity: a healing hit, `Combat.Heal`, natural regeneration or an effect that adds health directly.
- `EffectiveAmount { get; } -> int` `0.2.51` — Actual health points gained after the maximum-health cap (0 when `CancelableEvent.Canceled`; equals...
- `HealthAfter { get; } -> int` `0.2.51` — Projected health after the heal applies, capped at `PendingHitEvent.HealthMax` when positive (and never below...
- `Overheal { get; } -> int` `0.2.51` — Healing points lost above `PendingHitEvent.HealthMax` (0 when `CancelableEvent.Canceled`).

## EntityHurtEvent — An entity is about to take damage from a hit (Forge: LivingAttackEvent + LivingHurtEvent + LivingDamageEvent in one).
- `DamageByType { get; } -> DamageAmounts` `0.2.37` — Read-only whole damage points per type, using the engine's post-armour proportions and largest-remainder rounding...
- `IsRepeat { get; } -> bool` `0.2.77` — This blow was offered for this target a step or two ago and did not land: a handler canceled it, or the target is in...
- `Lethal { get; } -> bool` — The original amount would kill the target (cancel or lower it to keep the target alive).

## EntityKnockbackEvent — A hit is about to push an entity back or make it stagger (Forge: LivingKnockBackEvent).
- `Attacker { get; } -> EntityId` — The root attacker (the player for player hits, the creature for creature hits); None if unknown.
- `Direction { get; set; } -> Vector3` — The hit direction the push follows (attacker -> target).
- `Flags { get; } -> HitFlags` — The engine's hit flags of the hit.
- `HitShapeDamageFactor { get; } -> float` `0.2.80` — Damage factor configured on the custom hit shape that received the hit, or `1` when none.
- `HitShapeName { get; } -> string?` `0.2.80` — Name of the custom hit shape that received the hit, or `null` when the hit did not land on a named custom hit shape.
- `ImpactId { get; } -> uint` — The engine's impact instance id (one swing or projectile).
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the target, the part hit, the attacker or the source.
- `IsPlayer { get; } -> bool` — True when the target is a player.
- `Origin { get; } -> CombatOrigin` — Where the hit came from: the engine or a `Combat` call.
- `OriginalDirection { get; } -> Vector3` — The hit direction the engine produced, before any handler changed `EntityKnockbackEvent.Direction`.
- `OriginalReaction { get; } -> HitReaction` — The hit reaction the engine produced, before any handler changed `EntityKnockbackEvent.Reaction`.
- `OriginalStrength { get; } -> int` — The push-back force the engine produced, before any handler changed `EntityKnockbackEvent.Strength`.
- `Part { get; } -> EntityId` — The entity the hit landed on (a weakspot or body part); equals `EntityKnockbackEvent.Target` otherwise.
- `Position { get; } -> WorldPosition` — The hit point (metres).
- `Reaction { get; set; } -> HitReaction` — How hard the target staggers.
- `Source { get; } -> EntityId` — The direct source: weapon, projectile, spell or the attacker itself.
- `Step { get; } -> ulong` — The sim step the engine produced the hit in.
- `Strength { get; set; } -> int` — Push-back force 0..255 (the engine's pushBackForce).
- `Target { get; } -> EntityId` — The entity whose health the hit changes (a creature, not its weakspot).

## GameAttribute — The attribute pairs `Attributes` handles: a current value with a minimum and a maximum that the game computes (level, gear, buffs).
enum: Health, Stamina, Mana, BodyHeat, Oxygen, ShroudTime `0.2.63`

## GameComboSpeed `0.2.37` — How much skill nodes speed up a weapon's light-attack combo in the game's own data (`ActionSpeed.GameComboSpeedOf`, `ActionSpeed.GameComboSpeedWith`).
- `Combo { get; } -> TimeSpan` — The same with the nodes.
- `DefaultCombo { get; } -> TimeSpan` — The default combo's hand-over times added up (the game's sequence time).
- `DefaultLinks { get; } -> int` — The combo's swings without any node.
- `DisplayName { get; } -> string` — A readable label for this result, never null.
- `Factor { get; } -> double` — The default time per attack over the time per attack with the nodes: 1 when none of them shortens the combo.
- `Links { get; } -> int` — The combo's swings with the nodes (until a swing repeats).
- `SkillNames { get; } -> IReadOnlyList<string>` — The names players see for `GameComboSpeed.SkillNodes`, in the same order (never null).
- `SkillNodes { get; } -> IReadOnlyList<uint>` — The nodes whose earlier hand-over the combo took, each once (skill node ids).

## HealCause — What healed an entity (`EntityHealEvent.Cause`).
enum: Hit, Kiln, Regeneration, Attribute

## Health — An entity's health (engine health points).
- `Health()`
- `Health(int Current, int Max, bool Dead, bool HasActor, bool Invulnerable)`
- `Current { get; init; } -> int` — Health points now.
- `Dead { get; init; } -> bool` — The game's dead state (Actor state 7, read through the game's own state test) as its death check leaves it at the...
- `Fraction { get; } -> double` — Current health as a fraction of the maximum (0 when the maximum is 0 or less).
- `HasActor { get; init; } -> bool` — The entity has an Actor (creatures, players, NPCs).
- `Invulnerable { get; init; } -> bool` — Kiln god mode is on for it.
- `Max { get; init; } -> int` — The computed maximum.

## HitBlockedEvent `1.0.0` — A guard took a hit: somebody was blocking, and the hit cost them stamina instead of health.
- `AttackCategory { get; } -> byte` — The kind of attack as the raw number the game uses (typed: `HitBlockedEvent.Attacks`).
- `Attacker { get; } -> EntityId` — Who dealt the hit (the player for player hits, the creature for creature hits); None when the game names nobody (a...
- `Attacks { get; } -> AttackCategories` — The kinds of attack the hit belongs to: melee, ranged, magic and the others.
- `Blocker { get; } -> EntityId` — Who blocked: a player or a creature.
- `GuardBroken { get; } -> bool` — The hit also broke the guard: no stamina was left.
- `GuardMaterial { get; } -> HitMaterial?` — What the hit struck: the material of the shield or the weapon that blocked.
- `ImpactId { get; } -> uint` — The engine's impact instance id (one swing or projectile); 0 when none.
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): who blocked, the attacker or the source.
- `IsPlayer { get; } -> bool` — True when a player blocked.
- `OwnerPlayer { get; } -> EntityId` — The player behind the hit: `HitBlockedEvent.Attacker` when it is a player, or the owner of a summoned creature Kiln...
- `Position { get; } -> WorldPosition` — Where the hit met the guard (metres).
- `Source { get; } -> EntityId` — What the hit came from directly: a weapon, a projectile, a spell or the attacker itself.
- `SourceMaterial { get; } -> HitMaterial?` — What hit: the material of the attacker's weapon, claw or arrow.
- `StaminaCost { get; } -> int` — The stamina the hit took from the blocker, as the game's record of the hit has it; 0 when it cost none.
- `Step { get; } -> ulong` — The sim step the block was reported for.
- `WeaponCategory { get; } -> WeaponCategory?` — The class of the weapon that hit (`"Great Sword"`); null when the hit names none (most creatures) or the game's...

## HitFlags — The engine's HitEventFlags (what the hit was).
enum: None, Blocked, Parried, BlockBroken, Crit, Visceral, Backstab, Weakspot, SkillShot, Resistance, Immune, Ineffective, KillingBlow, Healing, Terrain, Building, ForceInterrupt

## HitMaterial `0.2.74` — What a hit struck, or what struck it, as the game knows it: the game picks a hit's sound and sparks by the two.
- `HitMaterial()`
- `HitMaterial(uint Id)`
- `static All { get; } -> IReadOnlyList<HitMaterial>` — Every material Kiln has a word for, sorted by word.
- `static ChainMail { get; } -> HitMaterial` — A player's chain mail ("player_armor_chainmail").
- `DisplayName { get; } -> string` — A name to show: "Plate armour", "Flesh", "Chain mail"; "Material 0x..." for a number without a word.
- `static Flesh { get; } -> HitMaterial` — Flesh, what most animals are ("armor_flesh").
- `static FromId(uint id) -> HitMaterial?` — The material of a number; null for 0, which is none.
- `Id { get; init; } -> uint` — The game's number (`keen::MaterialFeedbackId`).
- `IsArmour { get; } -> bool?` — True for plate and chain mail and the armoured foggers, what the game calls armoured; false for everything else Kiln...
- `static Leather { get; } -> HitMaterial` — The leather of the game's creatures ("armor_leather").
- `static Of(string word) -> HitMaterial` — `HitMaterial.TryFind`, throwing `ArgumentException` for a word the game has not.
- `static PlateArmour { get; } -> HitMaterial` — The plate of the game's armoured creatures ("armor_plate"): a blade on it rings and sparks.
- `static TryFind(string word, out HitMaterial material) -> bool` — The material with this word (any case).
- `Word { get; } -> string` — The game's own word ("armor_plate", "armor_flesh", "player_armor_chainmail", "weapon_blade", "terrain_stone"); ""...

## HitReaction — The engine's hit reaction (impact::HitReactionType): how hard the target staggers.
enum: None, VeryLight, Light, Medium, Heavy, Boss, LongStun, TrapStun, ThrowIntoAir

## HitResult — Outcome of one `Combat.Damage`, `Combat.DamageOfKind` or `Combat.Kill` hit.
- `HitResult(HitState State, EntityId Target, int Amount, int HealthBefore, int HealthAfter, bool KillingBlow, int Steps)`
- `Amount { get; init; } -> int` — The damage the hit asked for, after any `EntityHurtEvent` handler changed it.
- `Applied { get; } -> bool` — True when the engine applied the hit to the target (`HitState.Applied`).
- `Blocked { get; } -> bool` `0.2.77` — The target's guard took the hit (`HitFlags.Blocked`): it cost stamina and no health.
- `Flags { get; init; } -> HitFlags` `0.2.77` — What the game says happened to a hit of a damage kind (`Combat.DamageOfKind`): the flags of its...
- `HealthAfter { get; init; } -> int` — The target's health after the hit; -1 when it could not be read.
- `HealthBefore { get; init; } -> int` — The target's health before the hit; -1 when it could not be read.
- `KillingBlow { get; init; } -> bool` — The hit took the target from above 0 health to 0 or below.
- `Ok { get; } -> bool` `0.2.2` — The engine applied the hit (`HitResult.Applied`).
- `Reason { get; } -> string?` `0.2.2` — Why the hit was not applied; null when it was.
- `State { get; init; } -> HitState` — Whether the hit is still waiting, was applied or was dropped.
- `Steps { get; init; } -> int` — How many sim steps passed from the request until the hit reached its state.
- `Target { get; init; } -> EntityId` — The entity the hit was aimed at.

## HitState — Where a hit made by `Combat.Damage`, `Combat.DamageOfKind` or `Combat.Kill` stands.
enum: Pending, Applied, Dropped

## MaxHealthRefusal `0.2.39` — Why `Combat.RaiseMaxHealth`, `Combat.SetMaxHealth`, `Combat.ReleaseMaxHealth` or `Combat.GetMaxHealth` did nothing.
enum: None, NoHealth, Player, InvalidValue, Unavailable, TooMany, NoWorld, NoIdentity, ModUnloaded `1.0.0`

## MaxHealthResult `0.2.39` — An entity's maximum health and Kiln's share of it (`Combat.RaiseMaxHealth`, `Combat.SetMaxHealth`, `Combat.ReleaseMaxHealth`, `Combat.GetMaxHealth`).
- `MaxHealthResult(EntityId Entity, MaxHealthRefusal Refusal, int Current, int Max, int Natural, int Bonus, int Target, int OwnTarget)`
- `Bonus { get; init; } -> int` — What Kiln adds now: `Max - Natural`.
- `Current { get; init; } -> int` — Health now (after the call).
- `Entity { get; init; } -> EntityId` — The entity.
- `Fraction { get; } -> double` — Current health as a fraction of the maximum (0 when the maximum is 0 or less).
- `Max { get; init; } -> int` — The maximum now.
- `Natural { get; init; } -> int` — The maximum without Kiln's share: what the game makes of the creature's level, the player count and its buffs.
- `Ok { get; } -> bool` — The call worked (`MaxHealthResult.Refusal` is `MaxHealthRefusal.None`).
- `OwnTarget { get; init; } -> int` — The calling mod's own value ("at least" or "exactly"), 0 when it holds none.
- `Reason { get; } -> string?` — Why the call did nothing; null when it worked.
- `Refusal { get; init; } -> MaxHealthRefusal` — Why the call did nothing; `MaxHealthRefusal.None` when it worked.
- `Target { get; init; } -> int` — The highest value any mod holds on the entity ("at least" or "exactly"), 0 when none.

## ModAttribute `0.2.56` — A mod's own attribute (`Attributes.Define`): a value every entity has, which the game's gear, buffs, food, perks, talents and skill nodes grant exactly like its own...
- `Add(EntityId entity, double delta, ModAttributeSlot slot = ModAttributeSlot.Adder) -> double` — Adds `delta` to a slot of `entity` (default the Adder): a change from code that lasts while the entity is in the...
- `Default { get; } -> double` — The Base slot's start.
- `Description { get; } -> string?` — What it does, for the Kiln Attributes panel; null when the mod gave none.
- `DisplayName { get; } -> string` — The name players see; never null or empty.
- `DisplayValue(double value) -> string` — `value` as the game's Attributes screen would show it in `ModAttribute.Format` ("+15%", "12").
- `Format { get; } -> AttributeFormat` — What its number means and how it shows.
- `Get(EntityId entity) -> double` — The effective value for `entity` (the default when it has none of its own).
- `Get(EntityId entity, ModAttributeSlot slot) -> double` — One slot's value for `entity`, as `ModAttribute.Get`.
- `GetValues(EntityId entity) -> ModAttributeValues` — Every value of `entity` (server or host; on a joined client the slots are the defaults and `Value` is the server's).
- `Guid { get; } -> Guid` — The GUID that names `ModAttribute.Id` in game data and blocks (FNV-1a-32 of its bytes is `ModAttribute.Id`).
- `GuidOf(ModAttributeSlot slot) -> Guid` — The GUID of one slot, for a `Stat` or game data that changes that slot.
- `HasFormula { get; } -> bool` — True when a formula makes the effective value.
- `Id { get; } -> AttributeId` — The effective value's id.
- `IdOf(ModAttributeSlot slot) -> AttributeId` — The id of one slot (`ModAttributeSlot.Value` is `ModAttribute.Id`).
- `static implicit operator AttributeId(ModAttribute attribute) -> AttributeId` — The effective value's id.
- `Key { get; } -> string` — `<mod>:<name>`: the attribute's unique key (the mod that defined it, then its name).
- `Max { get; } -> double` — The highest effective value.
- `Min { get; } -> double` — The lowest effective value.
- `Mod { get; } -> string` — The id of the mod that defined it ("kiln" for Kiln's own).
- `Name { get; } -> string` — The name it was defined under (`"spell-echo"`).
- `Replicated { get; } -> bool` — True when Kiln clients get every player's value (`ModAttributeOptions.Replicated`).
- `Set(EntityId entity, double value, ModAttributeSlot slot = ModAttributeSlot.Base) -> double` — Sets a slot of `entity` (default the Base) to `value`, as `ModAttribute.Add`.
- `Shown { get; } -> bool` — True when the Kiln Attributes panel beside the character screen shows it (`ModAttributeOptions.Shown`).
- `Whole { get; } -> bool` — True when its modifiers take whole numbers (`AttributeFormat.Points`).

## ModAttributeBonus `0.2.56` — One mod attribute bonus an item carries: the attribute (or one of its slots) and the amount added while the item is active (in hand, worn, or the ammunition the...
- `Attribute { get; } -> AttributeId` — The attribute id: a mod attribute's own id (its value: adds to the Adder) or one of its slots' (`ModAttribute.IdOf`).
- `DisplayName { get; } -> string` — The attribute's name as players see it ("Spell Echo", "Spell Echo (Base)" for a slot); never null.
- `Equals(ModAttributeBonus other) -> bool`
- `ModAttribute { get; } -> ModAttribute?` — The mod attribute, or null when no mod loaded here defines this id (on a joined client: a server-side mod's...
- `static operator !=(ModAttributeBonus left, ModAttributeBonus right) -> bool`
- `static operator ==(ModAttributeBonus left, ModAttributeBonus right) -> bool`
- `Slot { get; } -> ModAttributeSlot` — The slot the amount goes to: `ModAttributeSlot.Value` (the Adder) for the attribute's own id.
- `Text { get; } -> string` — The bonus as an item's tooltip line says it: "+15% Spell Echo" (an attribute whose format is a share or a percent)...
- `Value { get; } -> double` — The amount, in the attribute's units (0.15 is 0.15 on the value: "15%" for a Percent attribute): what Kiln applies.

## ModAttributeChangedEvent `0.2.56` — A mod attribute's effective value changed for an entity (`ModAttribute`): gear put on or taken off, a buff that started or ended, a skill, a formula's inputs, code.
- `Attribute { get; } -> ModAttribute` — The attribute.
- `Entity { get; } -> EntityId` — The entity.
- `Involves(EntityId entity) -> bool` — Whether the event is about `entity`.
- `Value { get; } -> double` — The effective value now.

## ModAttributeOptions `0.2.56` — How a mod attribute is shown and how its value is made (`Attributes.Define`).
- `Default { get; init; } -> double` — The value every entity starts with: its Base slot before any modifier.
- `Description { get; init; } -> string?` — What it does, in a sentence, for the Kiln Attributes panel.
- `DisplayName { get; init; } -> string?` — The name players see (the Kiln Attributes panel, tooltips).
- `Format { get; init; } -> AttributeFormat` — What its number means and how it shows (`AttributeFormat.Points` also makes it whole: a modifier of it takes whole...
- `Formula { get; init; } -> AttributeFormula?` — Makes the effective value from other attributes (and this one's own slots): see `AttributeFormula`.
- `Max { get; init; } -> double` — The highest effective value (the clamp).
- `Min { get; init; } -> double` — The lowest effective value (the clamp).
- `Replicated { get; init; } -> bool` — Kiln clients get every player's value (the Kiln Attributes panel, your mod's client code).
- `Shown { get; init; } -> bool` — Shown in the Kiln Attributes panel beside the game's Attributes screen.

## ModAttributeSlot `0.2.56` — Which value of a `ModAttribute` a modifier changes or a read returns: the game's own "mod" shape, `Value = clamp(Base x Multiplier + Adder)`.
enum: Value, Base, Multiplier, Adder

## ModAttributeValues `0.2.56` — One entity's values of a `ModAttribute` (`ModAttribute.GetValues`).
- `ModAttributeValues()`
- `ModAttributeValues(double Base, double Multiplier, double Adder, double Slots, double Value, bool Own)`
- `Adder { get; init; } -> double` — The Adder slot.
- `Base { get; init; } -> double` — The Base slot.
- `Multiplier { get; init; } -> double` — The Multiplier slot.
- `Own { get; init; } -> bool` — True when the entity holds values of its own (else every field is the default).
- `Slots { get; init; } -> double` — `clamp(Base x Multiplier + Adder, Min, Max)`.
- `Value { get; init; } -> double` — The effective value: `Slots`, or the formula's result.

## PendingHitEvent — Common fields of a hit that is about to apply (`EntityHurtEvent`, `EntityHealEvent`).
- `Amount { get; set; } -> int` — Health points the hit changes, as a positive number.
- `AttackCategory { get; } -> byte` — The engine's attack category of the hit, as the raw number the game uses: its AttackCategoryMask (typed...
- `Attacker { get; } -> EntityId` — The root attacker (the player for player hits, the creature for creature hits); None if unknown.
- `Attacks { get; } -> AttackCategories` `0.2.56` — The kinds of attack the hit belongs to (melee, ranged, magic, ...): `PendingHitEvent.AttackCategory` typed.
- `DamageTypes { get; } -> ushort` — The engine's damage type mask (Cut, Pierce, Blunt, Fire, Ice, ...; bit order of DamageSetup).
- `Flags { get; } -> HitFlags` — The engine's hit flags: what kind of hit this is (blocked, critical, backstab and so on).
- `HealthBefore { get; } -> int` — The target's health when the event was built (-1 unknown, e.g. a destructible prop without Health yet).
- `HealthMax { get; } -> int` — The target's maximum health when the event was built (-1 when unknown).
- `HitShapeDamageFactor { get; } -> float` `0.2.80` — Damage factor configured on the custom hit shape that received the hit (already applied to...
- `HitShapeName { get; } -> string?` `0.2.80` — Name of the custom hit shape that received the hit, or `null` when the hit did not land on a named custom hit shape.
- `ImpactId { get; } -> uint` — The engine's impact instance id (one swing or projectile).
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the target, the part hit, the attacker or the source, the four entities...
- `IsPlayer { get; } -> bool` — True when the target is a player.
- `Origin { get; } -> CombatOrigin` — Where the hit came from: the engine or a `Combat` call.
- `OriginalAmount { get; } -> int` — The amount the engine (or the Combat call) produced, before any handler.
- `OwnerPlayer { get; } -> EntityId` `0.2.51` — Player entity responsible for the hit (`PendingHitEvent.Attacker` when it is a player, or a resolved summon owner)...
- `Part { get; } -> EntityId` — The entity the hit landed on (a weakspot or body part); equals `PendingHitEvent.Target` otherwise.
- `Position { get; } -> WorldPosition` — Hit point (metres).
- `ProgramId { get; } -> uint` `0.2.51` — Program hash for the engine damage calculation call when `kiln.combat.damage` is active; 0 for Kiln true damage or...
- `Reaction { get; } -> HitReaction` — How hard the hit makes the target stagger, as the engine decided it.
- `Source { get; } -> EntityId` — The direct source: weapon, projectile, spell or the attacker itself.
- `SourceMaterial { get; set; } -> HitMaterial?` `0.2.74` — What hit: the material of the weapon, claw or arrow, the other half of what the game picks the hit's sound and...
- `Step { get; } -> ulong` — Sim step in which the engine produced the hit.
- `Target { get; } -> EntityId` — The entity whose health changes (a creature, not its weakspot).
- `TargetMaterial { get; set; } -> HitMaterial?` `0.2.74` — What was hit, as the game sees it: armour, flesh, leather, wood.
- `WeaponCategory { get; } -> byte` — The engine's weapon category of the hit, as the raw number the game uses.

## PlayerDownedEvent `0.2.71` — A player went down (since 0.2.0-dev.33.23): the game marked them Dead.
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): the player, the killer or the source.
- `Killer { get; } -> EntityId` — Root attacker of the killing blow when it was a hit Kiln saw; None otherwise (a fall, drowning, the shroud...
- `Origin { get; } -> CombatOrigin` — Game/Kiln: the killing blow was a hit of that origin; Other: no hit.
- `Player { get; } -> EntityId` — The player that went down.
- `Position { get; } -> WorldPosition` — Where the player went down (metres).
- `Source { get; } -> EntityId` — The killing blow's direct source (weapon, projectile).
- `Step { get; } -> ulong` — The sim step the death was reported for.

## PlayerGaveUpEvent `0.2.71` — A downed player gave up and respawned (since 0.2.0-dev.33.23), at a flame altar or bed: the only way back in a world of one.
- `DownedStep { get; } -> ulong` — The sim step the player went down.
- `Health { get; } -> int` — The player's health when they were back (-1 unknown).
- `HealthMax { get; } -> int` — The player's maximum health (-1 unknown).
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): the player.
- `Player { get; } -> EntityId` — The player.
- `Position { get; } -> WorldPosition` — Where the player was when the downed state cleared (metres): where they lay, or already the respawn point, depending...
- `Step { get; } -> ulong` — The sim step the player was back.
- `const WindowSteps = 12 -> int` — The steps Kiln waits after a downed player is back for a revive, the game's respawn or its teleport, before it calls...

## PlayerHostility `0.2.30` — Which players' attacks can hit which players.
- `static Available { get; } -> bool` — The wraps are in (capability `combat.pvp`).
- `static Clear() -> void` — Withdraws every group and pair of this mod.
- `static ClearGroup(EntityId player) -> void` — Takes a player out of this mod's group (as `SetGroup(player, 0)`).
- `static GroupOf(EntityId player) -> int` — This mod's group of the player; 0 = none.
- `static IsHostile(EntityId attacker, EntityId target) -> bool` — The effective answer for an attacker's root player and a target player (any mod).
- `const MaxGroup = 4095 -> int` — The highest group number.
- `static SetGroup(EntityId player, int group) -> void` — Puts a player in one of this mod's groups (1..`PlayerHostility.MaxGroup`), until the player leaves, the mod clears...
- `static SetHostile(int groupA, int groupB, bool hostile = true) -> void` — Declares (or withdraws) that players of `groupA` and `groupB` can hit each other (symmetric).
- `static Status { get; } -> PlayerHostilityStatus` — Which parts work here, each false one with its reason.

## PlayerHostilityStatus `0.2.30` — Which parts of `PlayerHostility` work here (capabilities `combat.pvp`, `combat.pvp.masks`).
- `PlayerHostilityStatus(bool Natives, bool Masks, bool AreaQueries, int HostilePairs, ulong HitsMade, string? Reason)`
- `AreaQueries { get; init; } -> bool` — The faction-mask range queries are wrapped (false in 0.2.30: deferred, with the reason).
- `HitsMade { get; init; } -> ulong` — Answers the wraps changed to "enemy" since start.
- `HostilePairs { get; init; } -> int` — Group pairs declared now, all mods.
- `Masks { get; init; } -> bool` — filterFaction and hasFaction are wrapped.
- `Natives { get; init; } -> bool` — isEnemy, isFriend and filterFriends are wrapped (direct hits).
- `Reason { get; init; } -> string?` — Why a part is off, or null.

## PlayerRespawnEvent — A dead player is alive again (Forge: PlayerRespawnEvent): respawned at a flame altar / bed, revived by another player, or healed where they lay.
- `Health { get; } -> int` — The player's health after the respawn.
- `HealthMax { get; } -> int` — The player's maximum health.
- `Involves(EntityId entity) -> bool` `0.2.2` — For event filters (`EventFilter`): the player.
- `Player { get; } -> EntityId` — The player that is alive again.
- `Position { get; } -> WorldPosition` — Where the player is (metres).
- `Step { get; } -> ulong` — The sim step the respawn was reported for.

## PlayerRevivedEvent `0.2.71` — A downed player is back up where they lay (since 0.2.0-dev.33.23), and `PlayerRevivedEvent.Kind` says how: the game's revive (a friend held revive), a mod's...
- `Health { get; } -> int` — The player's health when the revive was reported (-1 unknown).
- `HealthMax { get; } -> int` — The player's maximum health (-1 unknown).
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): the player or the reviver.
- `Kind { get; } -> PlayerReviveKind` — How they got back up: a friend's revive, a mod's revive, or a heal.
- `Player { get; } -> EntityId` — The revived player.
- `Position { get; } -> WorldPosition` — Where the player is (metres).
- `Reviver { get; } -> EntityId` — Who revived them: the friend who held revive, the reviver a mod named; None for a revive without one and for a heal...
- `Step { get; } -> ulong` — The sim step the revive was reported for (for a heal: the step the downed state cleared).

## PlayerReviveKind `0.2.71` — How a downed player got back up (`PlayerRevivedEvent.Kind`; since 0.2.0-dev.33.23).
enum: Revive, KilnRevive, Heal

## PlayerReviveKindNames `0.2.71` — Names of `PlayerReviveKind` for players.
- `static DisplayName(this PlayerReviveKind kind) -> string` — The kind as players read it, in English: "Revived by a friend", "Revived by a mod", "Healed back up".

## RegenEvent `0.2.56` — One step of a pool's regeneration (`Combat.OnRegen`): whose pool, the game's rate now, and the `RegenEvent.Rate` the game applies.
- `DeltaSeconds { get; } -> float` — The step's length in seconds (the game multiplies `RegenEvent.Rate` by it).
- `Entity { get; } -> EntityId` — Whose pool regenerates.
- `GameRate { get; } -> float` — The game's rate this step, in points per second (the ramp, the pool's RechargeMod and the balancing factor included).
- `Pool { get; } -> RegenPool` — Which pool.
- `Rate { get; set; } -> float` — The rate the game applies this step, in points per second: starts at `RegenEvent.GameRate`, or at what the handler...

## RegenHandler `0.2.56` — A handler of `Combat.OnRegen`: reads one regeneration step and may change its `RegenEvent.Rate`.
- `Invoke(ref RegenEvent step) -> void`

## RegenPool `0.2.56` — A pool the game regenerates (`RegenEvent.Pool`).
enum: Health, Stamina, Mana, BodyHeat

## RegenPools `0.2.56` — The `RegenPool` values and their names.
Extension members (C# 14): call them on the receiver (`RegenPool.X`), not on `RegenPools`.
- `static All { get; } -> IReadOnlyList<RegenPool>` — Every pool `Combat.OnRegen` sees.
- `RegenPool.DisplayName { get; } -> string`
- `static DisplayNameOf(RegenPool pool) -> string` — The pool's readable name ("Health", "Body heat"); never null: a value outside the enum reads "Pool n".

## ReleaseEvent `0.2.56` — One spawn event of a shot (`Combat.OnRelease`): who fires, with which weapon and ammunition, from which sequence and event, how many projectiles the game rolled, and...
- `Ammo { get; } -> ItemId` — The ammunition: the arrow, or the staff's spell.
- `Chance { get; } -> float` — The event's chance (1: it always fires; the Multi Shot events' 0.2 and 0.25).
- `Consume { get; set; } -> bool` — Whether the extra projectiles spend the used item as the game's own do.
- `Count { get; set; } -> int` — How many projectiles the event fires.
- `const DefaultSpread = 5 -> float` — The `ReleaseEvent.Spread` a release starts with: 5 degrees between extra projectiles.
- `Direction { get; set; } -> Vector3?` — The world direction every projectile of the event launches along (the game's and the extras, which fan out from it...
- `EventConsumes { get; } -> bool` — The game's own projectiles of this event spend the used item (one arrow each): regular and special arrows.
- `EventIndex { get; } -> int` — This event among the playing sequence part's spawn events, in their order (0-based): the `k` of the registry's...
- `GameCount { get; } -> int` — The count the game rolled for this event (1 for every vanilla projectile).
- `IsOwnProjectile { get; } -> bool` — The event spawns the used item's own projectile (its template is empty): an arrow, a spell, a wand's bolt, a thrown...
- `IsProjectile { get; } -> bool` — The event is a projectile (the game wears the weapon once after it fires).
- `IsSequence(Guid sequence) -> bool` — True when the playing sequence is the one with this ActorSequenceResource GUID.
- `IsSkillGated { get; } -> bool` — The event needs a skill: an extra a skill adds (the Multi Shot events), not the shot's own projectile.
- `const MaxCount = 255 -> int` — The most projectiles one event can fire: 255.
- `Refund { get; set; } -> bool` — When the shot ends up firing nothing (`ReleaseEvent.Count` 0 from a `ReleaseEvent.GameCount` above 0): true skips...
- `RequiredSkill { get; } -> uint` — The skill node the event needs (the game's node id: FNV-1a-32 of the node's GUID), 0 for none.
- `SequenceId { get; } -> uint` — The playing action sequence: FNV-1a-32 of its ActorSequenceResource GUID (the id `Abilities.PlaySequence`'s...
- `static SequenceIdOf(Guid sequence) -> uint` — The game's id of an action sequence: FNV-1a-32 of its GUID's 16 bytes (the GUID's own byte order).
- `Shooter { get; } -> EntityId` — The actor whose sequence fires: the player (or a creature, whose ranged attacks are spawn events too).
- `ShotItem { get; } -> ItemId` — The item whose projectile the shot fires when `ReleaseEvent.IsOwnProjectile`: `ReleaseEvent.Ammo` when there is one...
- `SpeedScale { get; set; } -> float` — The factor of every projectile's launch velocity: 1 (the start) is the game's speed, 2 flies twice as fast, 0 drops...
- `Spread { get; set; } -> float` — Degrees of yaw between the extra projectiles: the first extra turns by +Spread, the second by -Spread, the third by...
- `Weapon { get; } -> ItemId` — The weapon the shot is made with: the held bow, wand or staff, or the thrown item (the game's used item).

## ReleaseHandler `0.2.56` — A handler of `Combat.OnRelease`: reads one shot's spawn event and may change its `ReleaseEvent.Count`, `ReleaseEvent.Spread`, `ReleaseEvent.Consume`...
- `Invoke(ref ReleaseEvent release) -> void`

## ShroudTimeAreas `0.2.63` — Allowed live areas.
enum: None, Dangerous, Outside

## ShroudTimeGain `0.2.63` — A synchronous server result, in whole seconds.
- `ShroudTimeGain()`
- `ShroudTimeGain(ShroudTimeOutcome Outcome, int Before, int After, int Maximum, int AppliedSeconds)`
- `After { get; init; } -> int` — Seconds remaining on readback.
- `AppliedSeconds { get; init; } -> int` — The confirmed increase in seconds.
- `Before { get; init; } -> int` — Seconds remaining when the server first read the timer, or zero if unavailable.
- `Maximum { get; init; } -> int` — The time limit in seconds at the initial reading, or zero if unavailable.
- `Outcome { get; init; } -> ShroudTimeOutcome` — Whether the server confirmed a gain, refused the request or could not verify a write.

## ShroudTimeOutcome `0.2.63` — Only Applied confirms an increase.
enum: Unavailable, Applied, InvalidAmount, WrongPhase, SessionChanged, Dead, UnknownFog, DeathFog, AreaDenied, Expired, InvalidRange, Full, Indeterminate

## WeaponCategory `0.2.37` — One of the game's weapon classes, which the game calls weapon categories: one-handed swords, greatswords, daggers, bows and the others the game's data has...
- `WeaponCategory()` — A class by the game's name of it (`"GreatSword"`).
- `WeaponCategory(string name)` — A class by the game's name of it (`"GreatSword"`).
- `DisplayName { get; } -> string` — A readable name for players and logs (`"Great Sword"` for `"GreatSword"`), never null.
- `Equals(WeaponCategory other) -> bool`
- `Id { get; } -> uint` — The game's id of the class's weapon category (`keen::WeaponCategoryId`: FNV-1a of the category's GUID, the weapon...
- `IsKnown { get; } -> bool` — Whether the game's data has this class (known once the item catalog was read, or on a joined client once the...
- `Name { get; init; } -> string` — The game's name of the class, never null (`default(WeaponCategory)` has `""`).
- `static operator !=(WeaponCategory left, WeaponCategory right) -> bool`
- `static operator ==(WeaponCategory left, WeaponCategory right) -> bool`
