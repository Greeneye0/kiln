# Creatures (Kiln.Creatures): part 2 of 2

## CreaturesStatus — What kiln.creatures can do on this build (`Creatures.Status`).
- `CreaturesStatus(bool Slots, bool AiHooks, bool ReadyBit, bool Arsenals, bool Reflection, bool Commands, bool Marks, bool LabReady, int Catalog, int CatalogLoaded, int EngineCreaturesMissing, int ArsenalCount, int Entities, int Layers, int PrivateCopies, int PendingFree, ulong StateChanges, ulong EventsDelivered, ulong EventsDropped, ulong CommandsSent, ulong MarksWritten, ulong CopyReads)`
- `AiHooks { get; init; } -> bool` — The enemy AI state hooks are installed.
- `ArsenalCount { get; init; } -> int` — How many arsenals the registry has.
- `Arsenals { get; init; } -> bool` — The arsenal registry is readable.
- `Catalog { get; init; } -> int` — How many templates the catalog has.
- `CatalogLoaded { get; init; } -> int` — Of those, how many the running game has loaded.
- `Commands { get; init; } -> bool` — The command program is active.
- `CommandsSent { get; init; } -> ulong` — How many commands were sent.
- `CopyReads { get; init; } -> ulong` — How many behaviour updates read a private `Enemy01BehaviorState` copy (a diagnostic counter).
- `EngineCreaturesMissing { get; init; } -> int` — Engine templates with enemy AI or villager state that the shipped catalog lacks (clones).
- `Entities { get; init; } -> int` — How many entities have value layers or private copies.
- `EventsDelivered { get; init; } -> ulong` — How many creature events were delivered.
- `EventsDropped { get; init; } -> ulong` — How many creature events were lost to a ring overflow.
- `LabReady { get; init; } -> bool` — The lab readiness switch file exists (`kiln/data/kiln.creatures/force-ready`).
- `Layers { get; init; } -> int` — How many value layers are active.
- `Marks { get; init; } -> bool` — The replication marks program is active.
- `MarksWritten { get; init; } -> ulong` — How many components the marks program marked for replication.
- `PendingFree { get; init; } -> int` — How many private copies wait to be freed.
- `PrivateCopies { get; init; } -> int` — How many private template copies are live.
- `ReadyBit { get; init; } -> bool` — The actor readiness bit resolved.
- `Reflection { get; init; } -> bool` — Field paths resolve through the game's reflection.
- `Slots { get; init; } -> bool` — Private template copies work (the template slot layout resolved).
- `StateChanges { get; init; } -> ulong` — How many enemy AI state changes Kiln saw (only while someone listens).

## CreatureStateEvent — The enemy AI changed state (enemy01 SetState): `CreatureStateEvent.From` to `CreatureStateEvent.To`, because of `CreatureStateEvent.Condition`.
- `Condition { get; } -> StateCondition` — The StateCondition HandleCondition was given (`StateCondition.Unknown` if none).
- `Entity { get; } -> EntityId` — The creature whose AI changed state.
- `From { get; } -> EnemyState` — The state it left.
- `Step { get; } -> ulong` — The server-world step it happened in.
- `Template { get; } -> CreatureTemplate?` — Its template (null when the entity is gone already).
- `To { get; } -> EnemyState` — The state it entered.

## CreatureTargetEvent — An active enemy AI's target changed (SelectedTargets[0]): `CreatureTargetEvent.Target` is the new one (None = lost), `CreatureTargetEvent.Previous` the old one.
- `Acquired { get; } -> bool` — The creature had no target and has one now.
- `Entity { get; } -> EntityId` — The creature whose target changed.
- `Lost { get; } -> bool` — The creature has no target now (`CreatureTargetEvent.Target` is none).
- `Previous { get; } -> EntityId` — The target it had before (`EntityId.None` = it had none).
- `State { get; } -> EnemyState` — The last AI state Kiln saw for the creature.
- `Step { get; } -> ulong` — The server-world step the change was seen in.
- `Target { get; } -> EntityId` — The new target (`EntityId.None` = it lost its target).

## CreatureTemplate — One creature/NPC template of the catalog.
- `CreatureTemplate(Guid Id, string Name, string DisplayName, CreatureKind Kind, CreatureFlags Flags, Faction Faction, int Level, int LevelMax, int EnemyClass, Guid Arsenal, Guid LootLabels, int LootSlotsMin, int LootSlotsMax, float XpMod, float Scale, Guid Model, Guid AnimationGraph)`
- `AnimationGraph { get; init; } -> Guid` — The animation graph's GUID.
- `Arsenal { get; init; } -> Guid` — The GUID of the arsenal (attacks and rules) its enemy AI uses; all zero when it has none.
- `ClassName { get; } -> string` — "Melee", "Ranger", "Mage" or "".
- `DisplayName { get; init; } -> string` — The name players see, never null or empty (since 0.2.0-dev.31.35; before, the shipped catalog's name or ""): Kiln's...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `CreatureTemplate.DisplayName` comes from: `DisplayNameSource.Catalog` or `DisplayNameSource.Derived`.
- `EnemyClass { get; init; } -> int` — 0 Melee, 1 Ranger, 2 Mage; -1 when the template is not an enemy.
- `Faction { get; init; } -> Faction` — The template's faction (`Faction.None` when it has none).
- `Flags { get; init; } -> CreatureFlags` — What the catalog knows about the template (boss, phases, saved, loaded, ...).
- `Id { get; init; } -> Guid` — The template's GUID.
- `IsBoss { get; } -> bool` — The template is a boss (`CreatureFlags.Boss`).
- `IsElite { get; } -> bool` `0.2.56` — The template is an elite: `CreatureRanks.IsElite` (the game marks elites only in a creature template's name; a mod...
- `IsLoaded { get; } -> bool` — The running game has the template (`CreatureFlags.Loaded`).
- `IsRuntime { get; } -> bool` — Found in the engine only (kiln.content clones): `CreatureFlags.Runtime`.
- `IsSaved { get; } -> bool` — Entities of the template can reach the save (`CreatureFlags.Saved`).
- `IsVillager { get; } -> bool` — The template is a villager or workshop NPC (`CreatureKind.Villager`).
- `Kind { get; init; } -> CreatureKind` — What AI program the template's entities run.
- `Level { get; init; } -> int` — The template's own level: its `Level` attribute.
- `LevelMax { get; init; } -> int` — The template's maximum level.
- `LootLabels { get; init; } -> Guid` — The GUID of the loot label collection its drops are rolled from (`RandomLoot.defaultLabels`).
- `LootSlotsMax { get; init; } -> int` — How many loot slots are rolled at most.
- `LootSlotsMin { get; init; } -> int` — How many loot slots are rolled at least.
- `Model { get; init; } -> Guid` — The model resource's GUID.
- `Name { get; init; } -> string` — The template name (`Enemy_Vukah_Melee` style).
- `Scale { get; init; } -> float` — The template's uniform scale (1 when it has none).
- `XpMod { get; init; } -> float` — The XP factor of a kill (`ExperienceSource.xpMod`).

## CreatureVariant — A creature variant: a base template (a vanilla template or a kiln.content clone) and the overrides Kiln applies to each of its creatures.
- `Ai { get; init; } -> Dictionary<string, string>` — Private AI settings: reflection path (Enemy01BehaviorState by default, or "Component.path") to value text, e.g....
- `Base { get; init; } -> string` — The base template: name, display name or GUID text.
- `DamageFactor { get; init; } -> float?` — Damage multiplier (`CreatureRef.DamageFactor`); null keeps the base template's.
- `DisableFeatures { get; init; } -> EnemyFeatures` — Enemy AI features to switch off for each creature (`FeatureAccess.Disable`).
- `EnableFeatures { get; init; } -> EnemyFeatures` — Enemy AI features to switch on for each creature (`FeatureAccess.Enable`).
- `Faction { get; init; } -> Faction?` — Faction of each creature (`CreatureRef.Faction`); null keeps the base template's.
- `Id { get; init; } -> string` — Unique id ("elite_vukah"); case-insensitive.
- `Level { get; init; } -> int?` — Level of each creature (`CreatureRef.Level`); null keeps the base template's.
- `LootDisabled { get; init; } -> bool?` — True switches random loot off, false switches it on (`LootAccess.Disabled`: the random part only, the creature's own...
- `LootLabels { get; init; } -> Guid?` — The loot label collection its drops are rolled from (`LootAccess.Labels`); null keeps the base template's.
- `LootSlots { get; init; } -> (int Min, int Max)?` — How many loot slots are rolled, as (min, max) (`LootAccess.Slots`); null keeps the base template's.
- `Name { get; init; } -> string?` — A display name for logs and Kiln clients (vanilla clients show the base template's own name).
- `Persist { get; init; } -> bool` — For templates the game saves (villagers, tamed animals): remember the variant with the entity (Kiln.Saves EntityData...
- `Resistances { get; init; } -> Dictionary<DamageKind, float>` — Damage susceptibility per kind (`CreatureRef.Resistance`: 1 = normal, 0 = immune, 2 = double).
- `Scale { get; init; } -> float?` — Uniform scale (`CreatureRef.Scale`); null keeps the base template's.
- `SpeedFactor { get; init; } -> float?` — Factor on all movement speeds (`CreatureRef.SpeedFactor`); null keeps them.
- `XpFactor { get; init; } -> float?` — XP factor of a kill (`CreatureRef.XpFactor`); null keeps the base template's.

## CreatureVariantAppliedEvent — A variant was applied to a creature (spawned by `Creatures.Spawn`, a natural spawn replaced by a spawn rule, or `CreatureVariants.Apply`).
- `Entity { get; } -> EntityId` — The creature the variant was applied to.
- `Natural { get; } -> bool` — A natural spawn (spawn rule), not a Kiln spawn.
- `Variant { get; } -> CreatureVariant` — The variant that was applied.

## CreatureVariants — The variant registry (per owner: a mod, or a data pack's "creatures" section).
- `static AddSpawnRule(CreatureSpawnRule rule) -> IDisposable` — Adds a natural-spawn rule for the calling mod (removed when it unloads, or when disposed).
- `static All { get; } -> IReadOnlyList<CreatureVariant>` — Registered variants.
- `static Apply(EntityId entity, string variantId) -> IReadOnlyList<string>` — Applies a registered variant to an existing creature (layers of the variant's owner).
- `static Get(string id) -> CreatureVariant?` — The registered variant with this id (case-insensitive), or null.
- `static Of(EntityId entity) -> CreatureVariant?` — The variant applied to an entity in this session, or null.
- `static Register(CreatureVariant variant) -> IDisposable` — Registers a variant for the calling mod (removed when it unloads, or when the result is disposed).
- `static SpawnRules { get; } -> IReadOnlyList<CreatureSpawnRule>` — Natural-spawn rules.

## DamageKind — DamageSusceptibility slots (attribute structure order).
enum: All, Physical, Cut, Pierce, Blunt, Wood, Stone, Metal, Poison, Explosion, SkillShot, Magical, MagicalBase, MagicalAdder, MagicalMultiplier, Fire, Fog, Ice, Lightning

## EnemyFeatures — ecs::EnemyFeature as a mask (bit = the game's enum value).
enum: None, UseTaunt, UseThreatSystem, UseBlocking, Move, Prowl, Rotate, RotateWhileStanding, Patrol, Roaming, ShowSpawnSequence, ReturnHome, FleeHome, Combat, Interact, TriggerAlarm, CallForHelp, Run, IdleTurn, BlockProjectiles, SearchForCover, MoveToMarker, Sleep, RunAround, Circling, StunnedState, Awareness, Investigate

## EnemyState — enemy01::State: the enemy AI's state machine.
enum: Invalid, Start, Idle, Dead, Spawning, Investigate, Combat, ReturnHome, FleeHome, WaitAtHome, ReactToNoise, Patrol, TurnAfterPatrol, WaitAfterPatrol, ControlledByAttack, Roaming, Flee, WaitAfterFlee, Falling, Hit, Guard, Interact, Landing, BlockProjectile, MoveToMarker, Sleep, Circling, AvoidWater, Revive, Stunned

## Faction — keen::FactionType.
enum: Environment, HitAll, Fogger, Vukah, Scavenger, Wildlife, WildBeast, Player, AutomatedPlayer, HitOthers, Skeleton, PlayerAlly, FarmAnimal, Cyclops, Drak, Ancients, None

## GuardOptions — How a guard follows and defends (`CreatureCommands.Guard`).
- `Assist { get; init; } -> bool` — What the target hits gets threat on the guard (default true).
- `CatchUpDistance { get; init; } -> double` — Teleport the guard next to its target when it is farther away than this (metres; 0 = never; default 30).
- `static readonly Default -> GuardOptions` — Follow, catch up and defend (the defaults below).
- `Defend { get; init; } -> bool` — Whoever hurts the target gets threat on the guard (default true).
- `static readonly EventOnly -> GuardOptions` — Only the game's StartGuardingEvent, nothing kept (the older behaviour).
- `Focus { get; init; } -> bool` — While it guards, the enemy AI features Awareness and Investigate are off for it (default true): the game's own...
- `HomeFollows { get; init; } -> bool` — Its home zone follows the target (default true): idle roaming, the leash and "return home" centre on the target...
- `Keep { get; init; } -> bool` — Send the order again when the game dropped it (default true).
- `StuckSeconds { get; init; } -> double` — Teleport it when it stayed within 1.5 m of one spot this long (seconds) while the target is out of its guard range...
- `Threat { get; init; } -> float` — Threat added per hit for `GuardOptions.Defend` / `GuardOptions.Assist` (default 2000; the Vukah's alarmed threshold...

## GuardOrder — One guard order Kiln keeps (`Creatures.GuardOrders`).
- `GuardOrder(EntityId Guard, EntityId Target, GuardOptions Options, string Owner)`
- `CatchUps { get; } -> int` — Catch-up teleports so far.
- `Guard { get; init; } -> EntityId` — The creature that guards.
- `Options { get; init; } -> GuardOptions` — The options the order was given with.
- `Owner { get; init; } -> string` — The owner of the order: the id of the mod that gave it, or "kiln.creatures" when no mod did.
- `Resent { get; } -> int` — Times the order was sent again because the game had dropped it.
- `Target { get; init; } -> EntityId` — The entity it guards.
- `ThreatsSent { get; } -> int` — Threat events sent for Defend / Assist.

## Is — Conditions.
- `static Custom(Func<NpcView, bool> check, double every = 1) -> RuleCondition` — Your own condition.
- `static Day { get; } -> RuleCondition` — It is day: 6 to 18.
- `static Game(string type, params (string Field, object? Value)[] fields) -> RuleCondition` — Any of the game's constraint kinds, by type name (`"StateConstrain"`) and field values as the game's reflection...
- `static HasBuff(Guid buff) -> RuleCondition` — The creature has this buff.
- `static HealthAbove(double fraction) -> RuleCondition` — Health at or above this fraction (0 to 1).
- `static HealthBelow(double fraction) -> RuleCondition` — Health at or below this fraction (0 to 1).
- `static InPhase(Guid phase) -> RuleCondition` — The creature is in this phase: Kiln's, or the game's on a body that has phases.
- `static InPhase(string name) -> RuleCondition` — The creature is in the calling mod's phase `name`, set by `Act.SetPhase` or `CreatureRef.SetPhase`.
- `static Job(uint id, uint arg = 0) -> RuleCondition` — A handler on the game's job thread, registered with `Arsenals.JobHandler`.
- `static Named(string name) -> RuleCondition` — A condition registered by name with `Arsenals.Condition`, here or in another mod.
- `static Night { get; } -> RuleCondition` — It is night: 18 to 6.
- `static TargetBetween(double min, double max) -> RuleCondition` — Combat target between these distances, metres.
- `static TargetBeyond(double metres) -> RuleCondition` — Combat target farther than these metres.
- `static TargetWithin(double metres) -> RuleCondition` — Combat target within these metres.
- `static TimeBetween(double from, double to) -> RuleCondition` — Time of day within [from, to) hours; wraps past midnight when from > to.

## JobHandlerInfo `1.0.0` — A job handler registered with `Arsenals.JobHandler` as kiln.creatures holds it now: its id and whose it is, never its function or user.
- `DisplayName { get; init; } -> string` — Whose and which, for a player or an admin: "\<holder>: job handler \<id>", the holder being the mod's name (its id...
- `Id { get; init; } -> uint` — The handler id, as `Arsenals.JobHandler` took it and Kiln's job rules name it.
- `Mine { get; init; } -> bool` — The handler is the calling mod's (the same mod load; a mod loaded again starts without the old load's).
- `Mod { get; init; } -> string?` — The id of the loaded mod whose handler it is; null when no mod registered it (native code: a native plugin called...

## MoveAlongOptions `1.0.0` — How `CreatureRef.MoveAlong` moves a creature.
- `Allies { get; init; } -> bool` — Moves a player's ally too, such as a tamed beast (default false: it is refused).
- `Arrive { get; init; } -> double` — How near a point counts as reached, in metres (0.5 to 50, default 2).
- `static readonly Default -> MoveAlongOptions` — The defaults below.
- `Fights { get; init; } -> MoveFights` — What it does with a fight on the way (default `MoveFights.OnTheWay`).
- `NeedsClearLine { get; init; } -> bool` — A point counts as reached only with nothing solid between it and the creature: not from behind a wall or a closed...
- `StuckAfter { get; init; } -> TimeSpan` — How long it may come no nearer before the move ends as `MoveEnd.Stuck` (2 to 120 seconds, default 15).
- `TimeLimit { get; init; } -> TimeSpan` — The longest the whole move may take (up to 1 hour); zero, the default: no limit.

## MoveAlongResult `1.0.0` — The answer of `CreatureRef.MoveAlong`.
- `MoveAlongResult(bool Ok, CreatureMove? Move, string? Reason)`
- `DisplayName { get; } -> string` — The answer in plain English (never null or empty).
- `Move { get; init; } -> CreatureMove?` — The move, or null when it was refused.
- `Ok { get; init; } -> bool` — The move has begun.
- `Reason { get; init; } -> string?` — Why it was refused, or null.

## MoveEnd `1.0.0` — How a move ended (`CreatureMove.Completion`).
enum: Arrived, Stuck, TimedOut, Gone, Cancelled

## MoveFights `1.0.0` — What a creature does with a fight while it moves (`MoveAlongOptions.Fights`).
enum: OnTheWay, Drop, Resume

## NpcView — What a condition or action sees on the tick thread: one creature, read when asked.
- `Creature { get; } -> CreatureRef` — The creature, with every `CreatureRef` API.
- `Entity { get; } -> EntityId` — The creature.
- `Health { get; } -> int` — Its health now; 0 when it is gone.
- `HealthFraction { get; } -> double` — Health as a fraction, 0 to 1.
- `HealthMax { get; } -> int` — Its maximum health; 0 when it is gone.
- `Info { get; } -> CreatureInfo?` — A snapshot of the creature, taken once per call; null when it is gone.
- `InPhase(string name) -> bool` — Its phase is this one of the calling mod's.
- `Position { get; } -> WorldPosition?` — Where it stands, null when it is gone.
- `State { get; } -> EnemyState` — Its enemy AI state; `EnemyState.Invalid` when it has none or is gone.
- `Target { get; } -> EntityId` — The combat target, default when it has none.
- `TargetDistance { get; } -> double?` — Metres to the combat target, null without one.

## RouseResult `1.0.0` — What `CreatureRef.Rouse` or `CreatureRef.Settle` did.
- `RouseResult(bool Ok, bool Changed, EnemyState Before, EnemyState After, string? Reason)`
- `After { get; init; } -> EnemyState` — Its AI state after the call.
- `Before { get; init; } -> EnemyState` — Its AI state before the call.
- `Changed { get; init; } -> bool` — This call wrote the state.
- `DisplayName { get; } -> string` — The answer in plain English (never null or empty).
- `Ok { get; init; } -> bool` — The creature could be asked.
- `Reason { get; init; } -> string?` — Why the state was left as it was, or why it could not be asked; null when it was written.

## RuleAction — An action of a rule.
- `ToJson() -> string` — The JSON the arsenal writer takes.

## RuleCondition — A condition of a rule or an attack.
- `Not() -> RuleCondition` — The opposite.
- `ToJson() -> string` — The JSON the arsenal writer takes.

## RuleIds — Ids of what rules name.
- `static Attack(string name) -> Guid` — The GUID of the calling mod's attack `name`.
- `static Derive(string mod, string kind, string name) -> Guid` — The derived GUID.
- `static Fnv(Guid g) -> uint` — FNV-1a-32 over a GUID's bytes: the game's id of a sequence or buff with that GUID.
- `static Phase(string name) -> Guid` — The GUID of the calling mod's phase `name`.

## RuleMode — When a rule is looked at.
enum: OnUpdate, OnEnter, OnExit, OnStartAttack, OnEndAttack, OnEnterState, OnExitState

## RulesStatus — What the rule system has resolved and done so far.
- `RulesStatus(bool Writer, bool Dispatcher, bool Attacks, bool AiSwitch, bool RuleHooks, bool AttackHooks, int Arsenals, int Tracked, int Overrides, int AiOff, int MapCapacity, int MapCount, ulong Constraints, ulong ConstraintsTrue, ulong Actions, ulong ActionsDropped, ulong Selects, ulong SelectsForced, ulong SelectsFiltered, ulong PicksWaiting, ulong FollowupsRefused, ulong Starts, ulong StartsOffOverride, ulong SequencesRefused, ulong PreNs, ulong PreCalls, ulong JobTicks, ulong JobCalls, ulong JobTickHz)`
- `Actions { get; init; } -> ulong` — Kiln actions fired.
- `ActionsDropped { get; init; } -> ulong` — Kiln actions lost to a full queue.
- `AiOff { get; init; } -> int` — Creatures whose AI Kiln switched off (0 off the tick).
- `AiSwitch { get; init; } -> bool` — The AI switch's field resolved.
- `Arsenals { get; init; } -> int` — Kiln's arsenals in the registry.
- `AttackHooks { get; init; } -> bool` — The attack hooks are installed now.
- `Attacks { get; init; } -> bool` — The attack override's targets resolved.
- `Constraints { get; init; } -> ulong` — Kiln constraints evaluated on the job threads.
- `ConstraintsTrue { get; init; } -> ulong` — Of those, the ones that were true.
- `Dispatcher { get; init; } -> bool` — The targets of the two rule hooks resolved.
- `FollowupsRefused { get; init; } -> ulong` — Combo follow-ups an override refused.
- `JobCalls { get; init; } -> ulong` — The job-thread side's calls so far.
- `JobTickHz { get; init; } -> ulong` — The counter's frequency: `JobTicks` / `JobTickHz` is seconds.
- `JobTicks { get; init; } -> ulong` — The job-thread side's cost so far, in counter ticks (rdtsc, while `Arsenals.Timing` is on).
- `MapCapacity { get; init; } -> int` — Capacity of the registry's lookup map.
- `MapCount { get; init; } -> int` — Entries in the registry's lookup map.
- `Overrides { get; init; } -> int` — Creatures with an attack override (0 off the tick).
- `PicksWaiting { get; init; } -> ulong` — Selections that waited for an override.
- `PreCalls { get; init; } -> ulong` — The tick side's calls so far.
- `PreNs { get; init; } -> ulong` — The tick side's cost so far, in nanoseconds.
- `RuleHooks { get; init; } -> bool` — The rule hooks are installed now.
- `Selects { get; init; } -> ulong` — The game's attack selections seen.
- `SelectsFiltered { get; init; } -> ulong` — Attacks an allow mask refused.
- `SelectsForced { get; init; } -> ulong` — Selections an override forced.
- `SequencesRefused { get; init; } -> ulong` — Attack sequences played by a rule that were refused.
- `Starts { get; init; } -> ulong` — Attacks started.
- `StartsOffOverride { get; init; } -> ulong` — Attacks started against an override (rewritten).
- `Tracked { get; init; } -> int` — Creatures in the published table (0 off the tick).
- `Writer { get; init; } -> bool` — Arsenals can be written (the registry map and the record layout were read).

## StateCondition — enemy01::StateCondition: why the state machine moved.
enum: Death, TargetSelected, TargetLost, IsFinished, TargetUnreachable, TargetOutsideLeash, NoiseHeard, ProjectileHeard, HasReachedNoAwarenessState, HasReachedLowAwarenessState, HasReachedHighAwarenessState, IsReadyToPatrol, IsReadyToInteract, IsReadyToTriggerAlarm, IsControlledByAttack, IsReadyForRoaming, IsReadyForCircling, WantsToFlee, HasBeenHit, HasBeenHitRecently, WasHookshotTargetRecently, IsFalling, HitReaction, NeedsToGuard, WantsToLand, NeedsToTurn, CanMoveToMarker, WantsToSleep, WantsToAvoidWater, Revive, IsExhausted, IsHelpingEnemy, NeedsToInvestigate, Unknown

## ThreatHoldResult `1.0.0` — What `CreatureRef.HoldThreat` or `CreatureRef.ReleaseThreat` did.
- `ThreatHoldResult(bool Ok, bool Held, bool Changed, string? Reason)`
- `Changed { get; init; } -> bool` — This call wrote or cleared the entry.
- `DisplayName { get; } -> string` — The answer in plain English (never null or empty).
- `Held { get; init; } -> bool` — The calling mod has an entry in the creature's threat memory.
- `Ok { get; init; } -> bool` — The creature could be asked.
- `Reason { get; init; } -> string?` — Why nothing was written, or why it was refused; null when it was written.

## Villager — One friendly NPC.
- `AnimationGraph { get; } -> AnimationGraphInfo?` `0.2.78` — The animation graph this villager uses (the one its template names, which a data rule can change), as this server...
- `Entity { get; } -> EntityId` — The villager's entity.
- `Follow(EntityId target, double distance = 4, double catchUp = 40) -> void` — Keeps walking after `target` (a GoTo when it is farther than `distance` + 2 m; since 0.2.0-dev.32, while it walks...
- `FollowWith(EntityId target, VillagerFollowOptions options) -> void` `0.2.33` — `Villager.Follow` with options (since 0.2.0-dev.32, mod API 0.2.33; Living Legends #45): how close he keeps, when he...
- `GoTo(WorldPosition target) -> void` — Walks to `target` (the game's GoToPosition).
- `HoldAt(WorldPosition spot, TimeSpan hold) -> void` `0.2.30` — Walks to `spot` (the game's GoTo) and keeps it there for `hold`, counted from this call (`Timeout.InfiniteTimeSpan`...
- `HoldAtWith(WorldPosition spot, TimeSpan hold, VillagerHoldOptions options) -> void` `0.2.36` — `Villager.HoldAt` with options (since 0.2.0-dev.32.3, Living Legends #51): `VillagerHoldOptions.KeepHome` (default...
- `Home { get; } -> WorldPosition?` `0.2.30` — Its home: where the game takes it back to and keeps it near, and what its bed must be near (the game's...
- `IsFollowing { get; } -> bool` — A `Villager.Follow` is running for it (false for a `Villager.Stay`).
- `IsHeld { get; } -> bool` `0.2.30` — Kiln holds it now: a `Villager.HoldAt` or a `Villager.Follow` runs.
- `const MaxRange = 256 -> double` `0.2.30` — The upper bound of the tested range for `Villager.SetRanges`: values past 256 m warn once and are still applied...
- `NpcId { get; } -> uint` — FNV-1a-32 of its template GUID, the id of the game's roster.
- `Position { get; } -> WorldPosition?` — Where it stands, null when it is gone.
- `Ranges { get; } -> VillagerRanges?` `0.2.30` — Its bed and work radius now, as it reads them (its template's, with the layers on its private copy: every mod's...
- `Release() -> void` `0.2.30` — Ends a `Villager.HoldAt`'s hold, a `Villager.Follow` and a `Villager.Stay`: the game (or the villager's routine...
- `ResetRanges() -> void` `0.2.30` — Takes the calling mod's `Villager.SetRanges` off: the template's values (or another mod's) again.
- `SetHome(WorldPosition home) -> Task<WorldWriteResult>` `0.2.30` — Makes `home` its home and leaves it where it stands (since 0.2.0-dev.31.33, Living Legends #26; `Villager.Teleport`...
- `SetRanges(double? bed = null, double? work = null) -> void` `0.2.30` — Sets its bed radius and/or work radius (metres, finite and above 0; tested 1 to `Villager.MaxRange`; null keeps that...
- `State { get; } -> VillagerState` — Its state machine now (Invalid when it is gone).
- `Stay() -> void` — Stays where it stands; its home and its bed stay as they are (since 0.2.0-dev.31.32: before, the spot became its home).
- `StopFollowing() -> void` — Ends a `Villager.Follow` or a `Villager.Stay`.
- `Teleport(WorldPosition at, float yawDegrees = 0) -> void` — Teleports it to `at` and makes that its home (the game's Reset, what its summon tool does).
- `WalkTo(WorldPosition point, double arriveRadius = 1) -> VillagerWalk` `0.2.61` — Requests a walk to `point` on the server step.

## VillagerAttackAsk `0.2.61` — A fighting villager's brain wants to start an attack: what a `VillagerAttackChooser` is asked about.
- `VillagerAttackAsk(VillagerCombatSnapshot Fight)`
- `DisplayName { get; } -> string` — The villager's name players see; never null or empty.
- `Fight { get; init; } -> VillagerCombatSnapshot` — His fight now: the villager, his order, the brain's target, his health, his style, the mod that gave the order.

## VillagerAttackChoice `0.2.61` — What a fighting villager does for one attack: the answer of a `VillagerAttackChooser`.
- `static Ability(string id) -> VillagerAttackChoice` — Casts a registered ability as him, as `Abilities.Cast(villager, id)` does (its cooldown, cost and `AbilityCastEvent`).
- `AbilityId { get; } -> string?` — The registered ability's id of an `VillagerAttackChoiceKind.Ability` choice; null otherwise.
- `static Default { get; } -> VillagerAttackChoice` — The brain's own attack, one of his style's moves (also what a chooser's null means).
- `DisplayName { get; } -> string` — The choice in words, for logs and pickers; never null or empty.
- `static Handled(TimeSpan hold) -> VillagerAttackChoice` — The chooser started the attack itself (`Abilities.TryPlaySequence` with his bow and arrows, its own damage, a long...
- `Hold { get; } -> TimeSpan` — How long the brain starts no attack of its own after a `VillagerAttackChoiceKind.Handled` choice; zero otherwise (a...
- `Kind { get; } -> VillagerAttackChoiceKind` — What it starts.
- `static readonly MaxHold -> TimeSpan` — The longest a chosen sequence or ability holds the brain's own attacks: Kiln's watchdog for one whose end it cannot see.
- `static Sequence(Guid sequence) -> VillagerAttackChoice` — Starts a game sequence on him, as `Abilities.TryPlaySequence(villager, sequence, SequenceOptions.Default)` does: the...
- `SequenceId { get; } -> Guid` — The game sequence (its ActorSequenceResource GUID) of a `VillagerAttackChoiceKind.Sequence` choice; empty otherwise.

## VillagerAttackChoiceKind `0.2.61` — What `VillagerAttackChoice` starts.
enum: Default, Sequence, Ability, Handled

## VillagerAttackChooser `0.2.61` — Decides what a fighting villager does for this attack.
- `Invoke(VillagerAttackAsk ask) -> VillagerAttackChoice?`

## VillagerAttacks `0.2.61` — Attack choices for fighting villagers (`VillagerCombat.Fight`): a mod picks what a villager does for each attack his brain starts, a game sequence, a registered...
- `static Choose(VillagerAttackChooser chooser) -> IDisposable` — Adds a chooser; dispose the result to take it off (it also goes when the calling mod unloads).
- `static Count { get; } -> int` — How many choosers are registered now.

## VillagerCombat `0.2.30` — Villager combat: a mod's orders to the game's villagers who can fight in this start (their template got a combat body from a `VillagerCombatBlock`).
- `static Available { get; } -> bool` — Capability `villagers.combat`: the death guard (kiln.combat), the villager brain gate (kiln.creatures) and the...
- `static CanFight(Villager villager) -> bool` — His template got a combat body in this start: he can fight.
- `static ClearTarget(Villager villager) -> VillagerCombatResult` `0.2.60` — He forgets the target he has now (`VillagerCombatSnapshot.Target`): the game's threat memory of it and his pick go...
- `static Fight(Villager villager, VillagerFightOrder order, VillagerFightOptions? options = null) -> VillagerCombatResult` — He fights: `order` says how, `options` with what.
- `static Fighting { get; } -> IReadOnlyList<VillagerCombatSnapshot>` — Every villager with a fight order now: fighting, downed, or watching a post as a civilian.
- `static Get(Villager villager) -> VillagerCombatSnapshot?` — His fight now; null when no mod ordered him.
- `static Order(Villager villager, VillagerFightOrder order) -> VillagerCombatResult` — A new order while he fights (or watches), with his options as they are.
- `static Stand(Villager villager) -> VillagerCombatResult` — Back to civilian: his enemy brain stops, his routine resumes where he stands, his body's own values come back.

## VillagerCombatChange `0.2.30` — Why a villager's fight changed (`VillagerCombatChangedEvent.Reason`).
enum: Order, Stand, Alarm, Calm, Downed, Recovered, PlayerLeft, TargetGone, ModUnloaded, Gone, Refused `0.2.32`

## VillagerCombatChangedEvent `0.2.30` — A villager's fight changed: his mode, his order, or both.
- `From { get; } -> VillagerCombatMode` — His mode before.
- `Order { get; } -> VillagerFightOrder?` — His order now (null: none; he is a civilian of his own).
- `Owner { get; } -> ModInfo?` — The mod whose order it is or was.
- `Reason { get; } -> VillagerCombatChange` — Why.
- `Refusal { get; } -> VillagerCombatRefusal` `0.2.32` — Why Kiln refused his order after taking it (`VillagerCombatChange.Refused`); `VillagerCombatRefusal.None` for every...
- `RefusalReason { get; } -> string?` `0.2.32` — The refusal in words, for a log line (`VillagerCombatChange.Refused`); null for every other change.
- `To { get; } -> VillagerCombatMode` — His mode now.
- `Villager { get; } -> Villager` — The villager.

## VillagerCombatMode `0.2.30` — What a villager is doing as far as villager combat goes (`VillagerCombatSnapshot.Mode`).
enum: Civilian, Fighting, Downed

## VillagerCombatRefusal `0.2.30` — Why `VillagerCombat` did not take an order.
enum: None, NotCombatReady, Busy, PlayerOffline, Downed, OrderedByAnotherMod, Unavailable, Other

## VillagerCombatResult `0.2.30` — What `VillagerCombat` did with an order.
- `VillagerCombatResult(bool Ok, VillagerCombatRefusal Refusal, string Reason)`
- `Ok { get; init; } -> bool` — It was taken.
- `Reason { get; init; } -> string` — In words, for a log line (empty when it was taken).
- `Refusal { get; init; } -> VillagerCombatRefusal` — Why not (`VillagerCombatRefusal.None` when it was).

## VillagerCombatSnapshot `0.2.30` — A villager's fight as Kiln holds it now.
- `VillagerCombatSnapshot(Villager Villager, VillagerCombatMode Mode, VillagerFightOrder? Order, EntityId Target, float Health, float MaxHealth, int Level, VillagerFightStyle Style, ModInfo? Owner)`
- `Health { get; init; } -> float` — His health.
- `Level { get; init; } -> int` — His level.
- `MaxHealth { get; init; } -> float` — His maximum health.
- `Mode { get; init; } -> VillagerCombatMode` — Civilian, fighting or downed.
- `Order { get; init; } -> VillagerFightOrder?` — His mod's order (null: none).
- `Owner { get; init; } -> ModInfo?` — The mod that gave the order (null: none).
- `Style { get; init; } -> VillagerFightStyle` — The moves he fights with.
- `Target { get; init; } -> EntityId` — His enemy brain's target now (None: none).
- `Villager { get; init; } -> Villager` — The villager.

## VillagerDownedOutcome `0.2.30` — What a villager does once he is up again after going down.
enum: GoHome, Recover, StayDown

## VillagerDownedPolicy `0.2.30` — What a villager with a combat body does when a lethal hit downs him.
- `static Default { get; } -> VillagerDownedPolicy` — Kiln's default: down for 20 seconds, up at 25 % health, home.
- `Duration { get; init; } -> TimeSpan` — How long he stays down before he gets up (greater than zero; tested 1 second to 1 hour).
- `RecoverHealth { get; init; } -> double` — His health when he gets up, as a share of his maximum (greater than 0; tested up to 1; 1 health at the least, and...
- `Then { get; init; } -> VillagerDownedOutcome` — What he does once he is up.

## VillagerDowningEvent `0.2.30` — A lethal hit downed a fighting villager (kiln.combat kept him at 1 health): his mod may choose what comes next, here, for him alone, by setting...
- `Attacker { get; } -> EntityId` — Who hit him (None: unknown).
- `Owner { get; } -> ModInfo?` — The mod whose order he fought for.
- `Policy { get; } -> VillagerDownedPolicy` — His policy.
- `Then { get; set; } -> VillagerDownedOutcome` — What he does once he is up (`VillagerDownedOutcome.StayDown`: he stays down until his mod stands him up or orders...
- `Villager { get; } -> Villager` — The villager.

## VillagerFightClass `0.2.61` — The class of a fighting villager's enemy brain: the game's own `keen::enemy01::EnemyClass` (`Enemy01BehaviorState.enemyClass`).
enum: Melee, Ranger, Mage

## VillagerFightOptions `0.2.30` — How a villager fights (`VillagerCombat.Fight`).
- `DamageFactor { get; init; } -> double` — A factor on the damage he deals (0 or more, tested 0 to 10).
- `Downed { get; init; } -> VillagerDownedPolicy` — What a lethal hit does: `VillagerDownedPolicy.Default` is down for 20 s at 1 health, then up at a quarter of his...
- `HealthFactor { get; init; } -> double` — A factor on his maximum health at his level (above 0, tested 0.1 to 10; the game's enemy scaling applies it at its...
- `Level { get; init; } -> int?` — His level (1 or more, tested 1 to 60; his health follows it).
- `Range { get; init; } -> VillagerFightRange?` `0.2.61` — The distance he keeps and his brain's class (the game's ranged and caster enemies' own: see `VillagerFightRange`).
- `Style { get; init; } -> VillagerFightStyle` — The moves he fights with (the player's own sequences): unarmed, sword and shield (the default) and dual daggers in...
- `Targetable { get; init; } -> bool` — Enemies may hit him while he fights (and a lethal hit downs him).

## VillagerFightOrder `0.2.30` — An order for a villager who fights (`VillagerCombat.Fight`, `VillagerCombat.Order`).
- `VillagerFightOrder(VillagerFightOrder original)`

## VillagerFightOrder.Attack `0.2.30` — He goes for `Target` (the game's threat, held as his target).
- `Attack(EntityId Target)`
- `Target { get; init; } -> EntityId` — What he attacks: an entity hostile to the players' side.

## VillagerFightOrder.Escort `0.2.30` — A Sidekick: he follows `Player` (the game's own guard order on the player, kept by Kiln), fights who hurts the player and what the player hits, and is teleported next...
- `Escort(EntityId Player, double Distance = 4, double CatchUp = 40)`
- `CatchUp { get; init; } -> double` — How far behind he may fall before the catch-up teleport (metres; 0: never, tested 10 to 500).
- `Distance { get; init; } -> double` — How close he keeps (metres; above 0, tested 1 to 30).
- `Player { get; init; } -> EntityId` — The player he follows.

## VillagerFightOrder.Hold `0.2.30` — A Vanguard who fights from the start: he holds `Post` and takes on hostiles within `Radius` metres of it.
- `Hold(WorldPosition Post, double Radius = 15, double Leash = 30)`
- `Leash { get; init; } -> double` — How far from the post he goes after an enemy (metres in a straight line; at least `Radius`).
- `Post { get; init; } -> WorldPosition` — Where he stands.
- `Radius { get; init; } -> double` — How near a hostile has to come before he takes it on (metres; above 0, tested 2 to 100).

## VillagerFightOrder.Watch `0.2.30` — A Vanguard who lives his own life until a hostile comes within `AlertRadius` metres of `Post`: then he fights (as a `Hold` of the post), and once no hostile was that...
- `Watch(WorldPosition Post, double AlertRadius = 25, TimeSpan CalmAfter = default(TimeSpan))`
- `AlertRadius { get; init; } -> double` — How near a hostile comes before he fights (metres; above 0, tested 2 to 100).
- `CalmAfter { get; init; } -> TimeSpan` — How long no hostile has to be near before he calms down (0 or more, tested up to 1 hour); zero (the default): 10...
- `Post { get; init; } -> WorldPosition` — The place he watches (his home, a gate).

## VillagerFightRange `0.2.61` — How far from his target a fighting villager stays, and from how far his attacks may start (`VillagerFightOptions.Range`): the class and preferred-distance band of the...
- `AttackFrom { get; init; } -> double?` — The nearest distance his style's attacks may start from (the arsenal's `minRange`; metres, 0 to...
- `AttackTo { get; init; } -> double?` — The furthest distance his style's attacks may start from (the arsenal's `maxRange`; metres, more than 0).
- `Class { get; init; } -> VillagerFightClass` — The brain's class (`enemyClass`).
- `DisplayName { get; init; } -> string` — A name for logs and UIs; never null.
- `Engaged { get; init; } -> double` — The distance he keeps once engaged (`preferedDistanceEngaged`; metres, zero or more).
- `EngagedVariation { get; init; } -> double` — How far the engaged distance may vary either way (`preferedDistanceEngagedVariation`; metres, zero or more).
- `static FromTemplate(string template) -> VillagerFightRange?` — The class and band a game enemy's template has (`Enemy01BehaviorState.enemyClass` and...
- `static Mage(double preferred = 12, double variation = 3) -> VillagerFightRange` — A caster band: `VillagerFightClass.Mage`, `preferred` +/- `variation`, engaged at two thirds of `preferred` with the...
- `Preferred { get; init; } -> double` — The distance he keeps before he is engaged (`combatSetup.preferedDistance`; metres, zero or more; the game's own...
- `static Ranger(double preferred = 10, double variation = 2) -> VillagerFightRange` — A ranged band: `VillagerFightClass.Ranger`, `preferred` +/- `variation`, engaged at 80% of `preferred` with the same...
- `Variation { get; init; } -> double` — How far the kept distance may vary either way (`preferedDistanceVariation`; metres, zero or more).

## VillagerFightStyle `0.2.30` — How a villager fights: one of the player's own melee move sets, merged into his animation graph by his villager combat block (`VillagerCombatBlock.Styles`).
enum: Unarmed, SwordAndShield, Greatsword, Hammer, DualDaggers

## VillagerFollowOptions `0.2.33` — How a villager follows (`Villager.FollowWith`).
- `CatchUp { get; init; } -> double` — Beyond this he is teleported next to the target with the engine's teleport (metres; 0 or less: never; default 40).
- `static readonly Default -> VillagerFollowOptions` — Follow's defaults: 4 m, a catch-up beyond 40 m, setting off beyond 6 m, aimed again while he walks, a catch-up after...
- `Distance { get; init; } -> double` — How close he keeps (metres, 0 or more, tested 1 m or more; default 4): he walks after the target until he is this near.
- `KeepHome { get; init; } -> bool` `0.2.36` — Since 0.2.0-dev.32.3 (Living Legends #51): keeps his home while he follows (default true, `Villager.Follow`'s too).
- `NoPathCatchUp { get; init; } -> TimeSpan` `0.2.36` — Since 0.2.0-dev.32.3 (Living Legends #50): when he has made no headway (less than 1 m) for this long while the...
- `ReAim { get; init; } -> bool` — While he walks, his GoTo is aimed again at where the target is now (default true; since 0.2.0-dev.32, Follow too)...
- `StartDistance { get; init; } -> double?` — He sets off once the target is farther than this (metres, at least `VillagerFollowOptions.Distance`); null...

## VillagerHoldMove `0.2.33` — Where the game took a held villager (`VillagerHoldMovedEvent.Reason`).
enum: Home, Elsewhere

## VillagerHoldMovedEvent `0.2.33` — A teleport took a villager Kiln holds at a spot (`Villager.HoldAt`) off it: mostly the game's own unstuck step, which teleports a villager whose walk makes no headway...
- `From { get; } -> WorldPosition` — Where he stood at Kiln's look before (up to about a second before the teleport).
- `Owner { get; } -> ModInfo?` — The mod whose hold it is (null: none, Kiln's own).
- `Reason { get; } -> VillagerHoldMove` — Where that is: home, or somewhere else.
- `Return { get; set; } -> bool` — Kiln takes him back to `VillagerHoldMovedEvent.Spot` with the engine's teleport (default true; false when the spot...
- `Spot { get; } -> WorldPosition` — The spot his hold keeps him at.
- `To { get; } -> WorldPosition` — Where the teleport put him.
- `Villager { get; } -> Villager` — The villager.

## VillagerHoldOptions `0.2.36` — How Kiln holds a villager at a spot (`Villager.HoldAtWith`).
- `static readonly Default -> VillagerHoldOptions` — `Villager.HoldAt`'s defaults.
- `KeepHome { get; init; } -> bool` — Keeps his home while he is held (default true; Living Legends #51).

## VillagerHoldUnreachableEvent `0.2.35` — A villager's walks to his `Villager.HoldAt` spot repeatedly ended where he stood, still off the spot.
- `At { get; } -> WorldPosition` — Where he stands when Kiln posts the event.
- `Attempts { get; } -> int` — The consecutive failed attempts that triggered this event (currently 3), not every GoTo a renewing mod sent.
- `Owner { get; } -> ModInfo?` — The mod whose hold it is (null: none, Kiln's own).
- `Reason { get; } -> VillagerHoldUnreachableReason` — The ground-ray classification after repeated failed walks; NoPath is also the fallback when the ray cannot answer.
- `Spot { get; } -> WorldPosition` — The requested hold spot, not the villager's current position.
- `Villager { get; } -> Villager` — The villager whose hold is still active.

## VillagerHoldUnreachableReason `0.2.35` — Why a held villager's spot appears unreachable, after repeated walks ended without progress.
enum: NoGround, InsideGround, NoPath

## VillagerRanges `0.2.30` — A villager's ranges, in metres.
- `VillagerRanges(double Bed, double Work)`
- `Bed { get; init; } -> double` — How far from its home its bed may be: the game's bed upkeep frees a bed farther away, and `Survivors.AssignBed`...
- `Work { get; init; } -> double` — How far it looks for a place to work, sit or look at.

## VillagerRecoveredEvent `0.2.30` — A downed villager is up again, at his recover health: a civilian going home, or fighting on.
- `Health { get; } -> int` — His health now.
- `Outcome { get; } -> VillagerDownedOutcome` — What he does now: `VillagerDownedOutcome.GoHome` (a civilian) or `VillagerDownedOutcome.Recover` (fighting on)...
- `Owner { get; } -> ModInfo?` — The mod whose order he fought for.
- `Villager { get; } -> Villager` — The villager.

## Villagers — Friendly NPCs (villagers, crafters, traders, recruited NPCs, clones): find them and command them.
- `static AppearedOrPresent -> Action<Villager>` `0.2.31` — Every villager in the world, once: first those already there when you subscribe (at the start of the next step)...
- `static Available { get; } -> bool` — True when kiln.creatures can send the game's NpcCommandEvent on this build.
- `static CanHold { get; } -> bool` `0.2.30` — Kiln can hold villagers here (`Villagers.HoldCapability`): a server world runs with kiln.routines' holds.
- `static CanSetHome { get; } -> bool` `0.2.30` — Kiln can set a villager's home here (`Villagers.HomeCapability`).
- `static DisplayName(this VillagerFightClass fightClass) -> string` `0.2.61` — The class as the game's enemy data names it ("Melee", "Ranger", "Mage"), or "Unknown" for an unrecognized value.
- `static DisplayName(this VillagerWalkState state) -> string` `0.2.61` — The walk state in words, or "Unknown" for an unrecognized value.
- `static Find(Guid template) -> Villager?` — The world's villager of a template (the game keeps one per NpcId); null when it has none.
- `const HoldCapability = "villagers.hold" -> string` `0.2.30` — The capability of `Villager.HoldAt`: kiln.routines holds villagers on this build (it needs `routines.decisions`).
- `const HoldRadius = 4 -> double` `0.2.30` — How far from its spot a held villager may stand before Kiln sends it back (metres): more than the game's walk falls...
- `const HomeCapability = "villagers.home" -> string` `0.2.30` — The capability of `Villager.SetHome`: kiln.creatures declared its tracked writes of the villagers' home (it needs...
- `static List() -> IReadOnlyList<Villager>` — Every villager in the world.
- `static NpcIdOf(Guid template) -> uint` — The roster id of a template: FNV-1a-32 of its GUID bytes.
- `static Of(EntityId entity) -> Villager?` — The villager behind an entity; null when it is not one (no DynamicActiveNpcState).
- `const WalkCapability = "villagers.walk" -> string` `0.2.61` — Villager walks (`Villager.WalkTo`) require worker commands with withdrawal, kiln.routines holds, path queries and...
- `const WalkFightingCapability = "villagers.walk.fighting" -> string` `0.2.61` — Observing a Hold or alarmed Watch returning to its own post requires `Villagers.WalkCapability`, villager combat and...
- `static Watch(EntityId entity) -> void` — Posts `VillagerStateEvent` about four times a second for this villager.

## VillagerState — keen::active_npc::State.
enum: Invalid, Start, FindBed, Idle, DecideTask, FindTarget, GoToTarget, Roam, Sleep, Sitting, Interacting, NpcSocializing, Eating, WaitingCloseToPlayer, AvoidBuildingCursor, AvoidWater, InsideWater, FinishTask

## VillagerStateEvent — A villager's state machine changed (`Villager.State`, the game's `DynamicActiveNpcState`).
- `Entity { get; } -> EntityId` — The villager's entity.
- `From { get; } -> VillagerState` — The state it left.
- `NpcId { get; } -> uint` — The villager's roster id: FNV-1a-32 of its template GUID (`Villager.NpcId`).
- `To { get; } -> VillagerState` — The state it entered.

## VillagerTargetChangedEvent `0.2.60` — A fighting villager's combat target changed: he picked one, dropped it, or changed to another.
- `Acquired { get; } -> bool` — He had no target and has one now.
- `Lost { get; } -> bool` — He has no target now.
- `Owner { get; } -> ModInfo?` — The mod whose order he fights for.
- `Previous { get; } -> EntityId` — The target he had at Kiln's last look (`EntityId.None`: none).
- `Target { get; } -> EntityId` — The target he has now (`EntityId.None`: none; he lost it or dropped it).
- `Villager { get; } -> Villager` — The villager.

## VillagerWalk `0.2.61` — A villager's walk to a point (`Villager.WalkTo`).
- `ArriveRadius { get; } -> double` — Within this many metres (3D) he has arrived, for civilians and fighters alike.
- `Cancel() -> void` — Ends the walk (`VillagerWalkState.Canceled`) unless it ended already.
- `Completion { get; } -> Task<VillagerWalkResult>` — Ends once with the outcome, after the walk released everything it held.
- `DisplayName { get; } -> string` — In words, never null or empty: "Walk of villager 1234: walking".
- `Dispose() -> void` — `VillagerWalk.Cancel`.
- `State { get; } -> VillagerWalkState` — Where the walk is now.
- `Target { get; } -> WorldPosition` — The point.
- `Villager { get; } -> Villager` — The villager.

## VillagerWalkResult `0.2.61` — How a `Villager.WalkTo` ended.
- `VillagerWalkResult(VillagerWalkState State, WorldPosition? Position, string? Reason)`
- `DisplayName { get; } -> string` — In words, never null or empty: "Arrived", "No route", ...
- `Ok { get; } -> bool` — True only for `VillagerWalkState.Arrived`.
- `Position { get; init; } -> WorldPosition?` — Where he stood when it ended; null when he is gone or unreadable.
- `Reason { get; init; } -> string?` — Why it did not arrive; null when `VillagerWalkResult.Ok`.
- `State { get; init; } -> VillagerWalkState` — How it ended (never `VillagerWalkState.PathPending` or `VillagerWalkState.Walking`).

## VillagerWalkState `0.2.61` — Where a `Villager.WalkTo` is.
enum: PathPending, Walking, Arrived, NoGrid, Unreachable, Stalled, Busy, Canceled, Superseded, Interrupted, Gone, Unavailable
