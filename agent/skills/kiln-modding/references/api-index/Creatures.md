# Creatures (Kiln.Creatures)

## Act — Actions.
- `static Attack(Guid attack) -> RuleAction` — Starts the attack with this GUID.
- `static Attack(string name) -> RuleAction` — Starts the calling mod's attack `name` through the game's own selection, past its style, range and constraints.
- `static Custom(Action<NpcView> run) -> RuleAction` — Your own action: queued when the rule fires, run on the tick thread in the next step with the full API.
- `static Game(string type, params (string Field, object? Value)[] fields) -> RuleAction` — Any of the game's action kinds, by type name (`"SetCombatStateAction"`) and field values.
- `static Job(uint id, uint arg = 0) -> RuleAction` — A handler on the game's job thread, registered with `Arsenals.JobHandler`.
- `static Named(string name) -> RuleAction` — An action registered by name with `Arsenals.Action`.
- `static SetPhase(Guid phase) -> RuleAction` — Sets the creature's phase by GUID.
- `static SetPhase(string name) -> RuleAction` — Sets the creature's phase (see `Is.InPhase`).

## AiAccess — Private template settings of one creature: field paths of a template component, by the game's reflection ("aggroSetup.viewRange"...
- `Get(string path) -> string` — The field as this entity reads it now (its copy, else the shared template).
- `Get(string path, out bool isPrivate) -> string` — The field as this entity reads it now, and whether it comes from this entity's private copy.
- `GetNumber(string path) -> double` — The field as a number: `AiAccess.Get` parsed with the invariant culture.
- `Override(Action<AiAccess> edit) -> void` — Several fields at once.
- `Reset(string? pathOrComponent = null) -> int` — Drops the calling mod's AI overrides (one path, one component, or all).
- `Set(string path, bool value) -> void` — Sets a boolean field (as `AiAccess.Set` does, with "true" or "false").
- `Set(string path, double value) -> void` — Sets a numeric field (as `AiAccess.Set` does, with the number written as text).
- `Set(string path, string value) -> void` — Sets a field (text: numbers, true/false, enum names, flags "A|B" or "+A -B", GUIDs, seconds for keen::Time).

## AnimalBedLostEvent `0.2.56` — A tamed animal lost its bed: it had one and has none now (the game let go of it, a path check failed, the bed went, another animal was given it, a mod took it).
- `Animal { get; } -> EntityId` — The animal.
- `Bed { get; } -> EntityId` — The bed it had (it may be gone).
- `Involves(EntityId entity) -> bool` — About `AnimalBedLostEvent.Animal` or `AnimalBedLostEvent.Bed` (an `EventFilter.Entities` filter).

## AnimalHungryChangedEvent `0.2.56` — A tamed animal turned hungry, or was fed and is no longer (the game's Food need, the hungry icon).
- `Animal { get; } -> EntityId` — The animal.
- `Hungry { get; } -> bool` — It is hungry now (`AnimalNeeds.Food` is set); false: it ate.
- `Involves(EntityId entity) -> bool` — About `AnimalHungryChangedEvent.Animal` (an `EventFilter.Entities` filter).
- `Needs { get; } -> AnimalNeeds` — All its unmet needs now.

## AnimalInfo `0.2.56` — One tamed animal or pet as the game keeps it now (`Animals.Find`, `Animals.List`): its needs, its feeders, its bed and its home.
- `Baby { get; init; } -> bool` — It is a baby that grows up later.
- `Bed { get; init; } -> EntityId` — Its bed (the animal's side of the link); `EntityId.None` when it has none.
- `BedRadius { get; init; } -> float` — How far from `AnimalInfo.Home` its bed search looks, in metres (its template's); 0 when unknown.
- `DisplayName { get; init; } -> string` — The name of the animal's own item, otherwise its readable kind or "Animal" and its entity id.
- `DisplayNameIn(string? language) -> string` `0.2.69` — Looks up the animal's item name in the requested language.
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `AnimalInfo.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The animal's entity (it changes at every load, like every entity's).
- `Feeders { get; init; } -> IReadOnlyList<EntityId>` — The feeders it eats from (up to 8): the ones its last search found with food, within reach.
- `FeederSearch { get; init; } -> AnimalSearch` — Where its search for feeders stands.
- `HasBed { get; } -> bool` — It has a bed.
- `Home { get; init; } -> WorldPosition?` — Its home, null when it has none: where it was placed or tamed (saved with the world).
- `Hungry { get; } -> bool` — The hungry icon: `AnimalNeeds.Food` is set.
- `IsPet { get; init; } -> bool` — The game counts it as a pet (a cat, dog or later kind), not a farm animal: pet bowls and pillows serve it.
- `Item { get; init; } -> ItemId` `0.2.69` — The farm animal, pet or baby item carried in `UsedItem`, or `ItemId.None` when absent or unrecognized.
- `Kind { get; init; } -> AnimalKind` — Its kind (its template's animal type).
- `KindName { get; init; } -> string` — The game's kind name with word breaks ("Sand Digger" since 0.2.0-dev.33.19), or an empty string when unavailable.
- `MealDue { get; init; } -> bool` — A meal is due: the game takes food from one of `AnimalInfo.Feeders` at its next feeding check, and counts it hungry...
- `Needs { get; init; } -> AnimalNeeds` — The needs the game counts as unmet now (what its icons show).
- `SearchRadius { get; init; } -> float` — How far from `AnimalInfo.Home` its other searches look (feeders, things of interest), in metres (its template's); 0...
- `Sheltered { get; } -> bool` — Its bed counts as sheltered: `AnimalNeeds.Shelter` is not set.
- `State { get; init; } -> AnimalState` — What its behaviour is doing now.
- `Target { get; init; } -> EntityId` — What it walks to or uses now (a bed, a feeder, something interesting); `EntityId.None` when nothing.
- `Template { get; init; } -> Guid?` — Its template's GUID; null when Kiln could not read it.
- `TemplateName { get; init; } -> string?` — Its template's name (`Animal_Pet_Cat_01_Black`); null when Kiln could not read it.
- `UnreachableBeds { get; init; } -> IReadOnlyList<EntityId>` — Beds its last path checks could not reach (up to 4).

## AnimalKind `0.2.56` — What kind of animal the game says it is (its template's animal type), by the game's names.
enum: Unknown, None, Fish, FarmAnimal, Bunny, Catdeer, Goat, SandDigger, Turkey, Yak, Capybara, Pet, Cat, Dog, Panda

## AnimalNeeds `0.2.56` — The needs the game counts as unmet for a tamed animal: what its icons show (the game's own needs bits, sent to every player).
enum: None, Shelter, Sleep, Food

## AnimalResult `0.2.56` — The answer to a write of `Animals`, after the game took it (a step or two; `Animals.Reset` a few more).
- `Animal { get; init; } -> EntityId` — The animal.
- `Bed { get; init; } -> EntityId` — The bed it was given (`Animals.AssignBed`); `EntityId.None` otherwise.
- `Displaced { get; init; } -> EntityId` — The animal that lost `AnimalResult.Bed` to it; `EntityId.None` when the bed was free.
- `Ok { get; init; } -> bool` — Every write was taken (or there was nothing to change).
- `Reason { get; init; } -> string?` — Why not, when not `AnimalResult.Ok`; null otherwise.
- `Writes { get; init; } -> IReadOnlyList<WorldWriteResult>` — The game's answer to each write, in the order they were asked.

## Animals `0.2.56` — The game's tamed farm animals and pets: their needs (the hungry icon), the feeders they eat from, their beds and their homes; and the repairs a mod can make...
- `static AssignBed(EntityId animal, EntityId bed) -> Task<AnimalResult>` — Gives the animal `bed`, the way the game links an animal to the bed its search found (both ends: the animal's bed...
- `static AutoRepair(TimeSpan? stuckFor = null) -> IDisposable` — Turns Kiln's automatic repair on: every tamed animal whose feeder search has waited on one query for `stuckFor` or...
- `static AutoRepairAfter { get; } -> TimeSpan?` — The threshold `Animals.AutoRepair` works with now: the shortest any mod or admin asked for; null when it is off.
- `static BedsFor(EntityId animal) -> IReadOnlyList<AnimalTargetInfo>` — The beds the game's own bed search would pick from for `animal`, nearest to it first: beds that serve its kind...
- `static CanRead { get; } -> bool` — The reads work here (`Animals.ReadCapability`).
- `static CanWrite { get; } -> bool` — The writes work here (`Animals.WriteCapability`).
- `static Find(EntityId animal) -> AnimalInfo?` — The tamed animal or pet `animal` is, now; null when it is none (no such entity, a wild animal, not an animal).
- `static Fits(EntityId animal, EntityId target) -> bool` — Whether `target` serves `animal`'s kind (the game's own kinds test, as `AnimalTargetInfo.Fits`); false when either...
- `static List() -> IReadOnlyList<AnimalInfo>` — Every tamed animal and pet in the server world now, with its needs, feeders, bed and home.
- `const ReadCapability = "animals.read" -> string` — The capability of the reads: the game's tamed animals' layout is known on this build (kiln.types).
- `static Reset(EntityId animal, bool keepBed = false) -> Task<AnimalResult>` — Resets the animal's searches and links the way picking it up and putting it down does, and keeps the animal (its...
- `static SetHome(EntityId animal, WorldPosition home) -> Task<AnimalResult>` — Makes `home` the animal's home and leaves it where it stands.
- `static Target(EntityId target) -> AnimalTargetInfo?` — The bed or feeder `target` is, now; null when it is none.
- `static Targets() -> IReadOnlyList<AnimalTargetInfo>` — Every bed and feeder for tamed animals in the server world now (pillows, bowls, troughs), with the kinds it serves...
- `static UnassignBed(EntityId animal) -> Task<AnimalResult>` — Takes the animal's bed from it (both ends).
- `const WriteCapability = "animals.write" -> string` — The capability of the writes (`Animals.Reset`, `Animals.AssignBed`, `Animals.UnassignBed`, `Animals.SetHome`): the...

## AnimalSearch `0.2.56` — Where a tamed animal's search for feeders stands (its food source search and the path checks after it).
enum: Idle, Running, Ending

## AnimalState `0.2.56` — What a tamed animal's behaviour is doing now (the game's animal states, by their names).
enum: Unknown, Invalid, Init, Start, Idle, Roam, Sitting, Sleep, Wakeup, Eating, Interested, GreetPlayer, AvoidBuildingCursor, AvoidWater, DrinkWater, SwimInPlace, FinishTask

## AnimalTargetInfo `0.2.56` — One bed or feeder for tamed animals (`Animals.Target`, `Animals.Targets`): what it serves and who uses it.
- `Available { get; init; } -> bool` — The game counts it usable (false while it stands in water).
- `DisplayName { get; init; } -> string` — The name players see for it, never null or empty: the name of the item that placed it (a placed bed or feeder - the...
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `AnimalTargetInfo.DisplayName` comes from.
- `Entity { get; init; } -> EntityId` — The bed's or feeder's entity.
- `Fits(AnimalInfo animal) -> bool` — Whether it serves `animal`'s kind: the test the game's own searches make (its kinds, FarmAnimal for every farm...
- `Fits(AnimalKind kind) -> bool` — Whether it serves animals of `kind` (the same test as `AnimalTargetInfo.Fits`).
- `FoodItem { get; init; } -> ItemId` `0.2.65` — The first nonzero `itemId` in slot order in the feeder template's first `ItemCollectionComponent` (since...
- `IsBed { get; init; } -> bool` — It is a bed (a pillow).
- `IsFood { get; init; } -> bool` — It is a feeder (a bowl or trough).
- `Kinds { get; init; } -> IReadOnlyList<AnimalKind>` — The kinds it serves; empty: every kind.
- `Occupant { get; init; } -> EntityId` — The animal it is linked to (a bed's sleeper, a feeder's eater while it goes there); `EntityId.None` when free.
- `Position { get; init; } -> WorldPosition?` — Where it stands; null when unknown.
- `Sheltered { get; init; } -> bool?` — Whether the game counts the place sheltered (its own shelter check); null when it has no shelter check.
- `Template { get; init; } -> Guid?` — Its template's GUID; null when Kiln could not read it.
- `TemplateName { get; init; } -> string?` — Its template's name (`Animal_Pet_Housing_Sleeping_Bed_Cat`); null when Kiln could not read it.

## ArsenalAttack — One attack of an arsenal.
- `Abort { get; init; } -> List<RuleCondition>?` — Ends it when one holds.
- `Chance { get; init; } -> double?` — The attack's `selectionChance`: the game rolls under it when it selects an attack.
- `Execution { get; init; } -> List<RuleCondition>?` — Must hold for it to start once picked.
- `Fields { get; init; } -> Dictionary<string, object?>?` — Any other field of `AttackDesscription`, by the game's name (speed, cooldownGroupID, ...).
- `Flags { get; init; } -> string[]?` — The attack's `flags` as the game's names.
- `Id { get; init; } -> Guid?` — The GUID when the attack needs a given one; else it follows from `ArsenalAttack.Name`.
- `MaxRange { get; init; } -> double?` — The longest distance to the target at which the attack is available (`maxRange`).
- `MinRange { get; init; } -> double?` — The shortest distance to the target at which the attack is available (`minRange`).
- `Modify { get; init; } -> Guid?` — Change the base arsenal's attack with this GUID instead of adding one.
- `ModifyIndex { get; init; } -> int?` — Change the base arsenal's attack with this index instead of adding one.
- `Name { get; init; } -> string?` — Its name in this mod; `Act.Attack` and `AttackControl.Force` take it.
- `Selection { get; init; } -> List<RuleCondition>?` — Must hold for the game to pick it.
- `Sequence { get; init; } -> Guid?` — The `ActorSequenceResource` it plays.
- `Style { get; init; } -> string[]?` — When the game considers it (`keen::enemy01::AttackStyle`): Normal, Retaliate, CounterAttack, StunBreak, Special...
- `Threat { get; init; } -> double?` — The attack's `threat` value.

## ArsenalHandle — A mod's additions to one arsenal.
- `Dispose() -> void` — Takes this mod's additions out; the game's arsenal comes back when nothing else adds to it.
- `Id { get; } -> Guid` — The arsenal's GUID: set it on a creature with `CreatureRef.Arsenal` or a variant's AI values.

## ArsenalInfo — An arsenal as the AI reads it now.
- `ArsenalInfo(Guid Id, bool IsKiln, ulong Address, IReadOnlyList<ArsenalInfo.Attack> Attacks, IReadOnlyList<ArsenalInfo.Rule> Rules, IReadOnlyList<string> Problems)`
- `Address { get; init; } -> ulong` — The address of the arsenal record in memory, for diagnostics.
- `Attacks { get; init; } -> IReadOnlyList<ArsenalInfo.Attack>` — Its attacks, in index order.
- `Id { get; init; } -> Guid` — The arsenal's GUID.
- `IsKiln { get; init; } -> bool` — Kiln's additions are installed in this arsenal (from `Arsenals.Define` or `Arsenals.Extend`), not only the game's...
- `Problems { get; init; } -> IReadOnlyList<string>` — What went wrong writing it, such as a limit of the base arsenal (32 attacks, 32 rules) that left some additions out.
- `Rules { get; init; } -> IReadOnlyList<ArsenalInfo.Rule>` — Its rules, in index order.

## ArsenalInfo.Attack — One attack of an arsenal, as the AI reads it.
- `Attack(int Index, Guid Id, Guid Sequence, int Style)`
- `Id { get; init; } -> Guid` — The attack's GUID.
- `Index { get; init; } -> int` — The attack's index in the arsenal (`AttackControl.Force` takes it).
- `Sequence { get; init; } -> Guid` — The GUID of the sequence it plays.
- `Style { get; init; } -> int` — The attack's style mask: bits of the game's `keen::enemy01::AttackStyle`.

## ArsenalInfo.Rule — One rule of an arsenal, as the AI reads it.
- `Rule(int Index, Guid Id, int Mode, int When, int Actions)`
- `Actions { get; init; } -> int` — How many actions the rule has.
- `Id { get; init; } -> Guid` — The rule's GUID (all zero when it has none).
- `Index { get; init; } -> int` — The rule's index in the arsenal.
- `Mode { get; init; } -> int` — The rule's mode: a `RuleMode` value.
- `When { get; init; } -> int` — How many conditions the rule has.

## ArsenalRule — One rule: when, if, then.
- `AbortIf { get; init; } -> List<RuleCondition>?` — Conditions that abort the rule when one holds.
- `Chance { get; init; } -> double` — Chance it fires when its conditions hold, 0 to 1.
- `Cooldown { get; init; } -> double` — Seconds a rule rests after it fired.
- `Do { get; init; } -> List<RuleAction>` — What the rule does when it fires, in order.
- `Every { get; init; } -> double` — Seconds between checks of an OnUpdate rule, at least.
- `EveryMax { get; init; } -> double?` — Seconds between checks, at most.
- `If { get; init; } -> List<RuleCondition>` — Conditions that must all hold for the rule to fire.
- `Modify { get; init; } -> Guid?` — Change the base arsenal's rule with this GUID instead of adding one.
- `ModifyIndex { get; init; } -> int?` — Change the base arsenal's rule with this index instead of adding one.
- `Name { get; init; } -> string?` — Its name in this mod.
- `When { get; init; } -> RuleMode` — When the game looks at the rule.

## ArsenalRulesStatus — What the arsenal rule system has resolved and done so far (`Arsenals.RulesState`).
- `ArsenalRulesStatus(bool Writer, bool Dispatcher, bool Attacks, bool AiSwitch, bool RuleHooks, bool AttackHooks, int Arsenals, int Tracked, int Overrides, int AiOff, int MapCapacity, int MapCount, ulong Constraints, ulong ConstraintsTrue, ulong Actions, ulong ActionsDropped, ulong Selects, ulong SelectsForced, ulong SelectsFiltered, ulong PicksWaiting, ulong FollowupsRefused, ulong Starts, ulong StartsOffOverride, ulong SequencesRefused, ulong PreNs, ulong PreCalls, ulong JobTicks, ulong JobCalls, ulong JobTickHz)`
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

## Arsenals — Arsenals as data, and rules with Kiln's own kinds.
- `static Action(string name, Action<NpcView> run) -> void` — Registers an action by name for rules that name it (`Act.Named`, `{"custom": name}` in a data pack).
- `static Actions { get; } -> IReadOnlyList<NamedCodeInfo>` `1.0.0` — Every action registered by name now (`Arsenals.Action`, `Blocks.Action`), by name (ordinal): every mod's and Kiln's...
- `static Available { get; } -> bool` — True when arsenals can be written on this build.
- `static Condition(string name, Func<NpcView, bool> check, double every = 1) -> void` — Registers a condition by name for rules that name it (`Is.Named`, `{"custom": name}` in a data pack).
- `static Conditions { get; } -> IReadOnlyList<NamedCodeInfo>` `1.0.0` — Every condition registered by name now (`Arsenals.Condition`, `Blocks.Condition`), by name (ordinal): every mod's...
- `static ConditionStats(RuleCondition condition) -> (ulong Evaluated, ulong True)` — How many times a condition slot was evaluated, and came out true.
- `static Define(string name, ArsenalSpec spec) -> ArsenalHandle` — A new arsenal of the calling mod: GUID `UUIDv5(<mod>:arsenal:<name>)`.
- `static Extend(Guid arsenal, ArsenalSpec spec) -> ArsenalHandle` — Adds to an arsenal the game has, for every creature that uses it, by its GUID.
- `static Extend(string template, ArsenalSpec spec) -> ArsenalHandle` — Adds to the arsenal a template names.
- `static FindAction(string name) -> NamedCodeInfo?` `1.0.0` — The action `Arsenals.Action` (or `Blocks.Action`) registered under `name`, as rules name it: whose it is, never the...
- `static FindCondition(string name) -> NamedCodeInfo?` `1.0.0` — The condition `Arsenals.Condition` (or `Blocks.Condition`) registered under `name`, as rules name it: whose it is...
- `static FindJobHandler(uint id) -> JobHandlerInfo?` `1.0.0` — The job handler `Arsenals.JobHandler` registered under `id`, as kiln.creatures holds it now: whose it is...
- `static Info(Guid id) -> ArsenalInfo?` — The arsenal with this GUID as the AI reads it now, or null.
- `static JobHandler(uint id, nint function, nint user = 0) -> void` — Registers a handler for `Is.Job` and `Act.Job`, with any id but 0: an `[UnmanagedCallersOnly]` function...
- `static JobHandlers { get; } -> IReadOnlyList<JobHandlerInfo>` `1.0.0` — Every job handler kiln.creatures holds now (`Arsenals.JobHandler`), by id: every mod's and native code's...
- `static OfTemplate(string template) -> Guid?` — The arsenal a template names, or null.
- `static PumpCost { get; } -> (double Milliseconds, long Pumps)` — What the tick side of Kiln's kinds has cost so far: this mod's and other mods' conditions, actions and picks, in the...
- `static Refresh() -> int` — Rebuilds Kiln's arsenals from the game's current data; Kiln.Creatures does this after a content change.
- `static RulesState { get; } -> ArsenalRulesStatus?` — What the arsenal rule system resolved and what ran; null without kiln.creatures.
- `static SelfTest() -> (int Checked, int Bad)` — Reads every arsenal of the game and writes it back through the writer in memory: how many, and how many differ.
- `static Status { get; } -> RulesStatus?` — What resolved and what ran; null without kiln.creatures.
- `static Timing { get; set; } -> bool` — Times the job-thread side (`ArsenalRulesStatus.JobTicks`); a few nanoseconds per Kiln kind while on.

## ArsenalSpec — What to write into an arsenal.
- `Attacks { get; init; } -> List<ArsenalAttack>` — The attacks to write: new ones, or changes to the base arsenal's.
- `From { get; init; } -> Guid?` — A new arsenal starts with this one's attacks and rules (the low-level way; a block does not name one).
- `PickAttack { get; init; } -> Func<NpcView, string?>?` — Decides the attack for each creature, on the tick thread, every `ArsenalSpec.PickEvery` seconds: an attack name or...
- `PickEvery { get; init; } -> double` — Seconds between the calls of `ArsenalSpec.PickAttack` and `ArsenalSpec.PickTarget` for a creature.
- `PickTarget { get; init; } -> Func<NpcView, EntityId>?` — Decides the combat target for each creature, on the tick thread, every `ArsenalSpec.PickEvery` seconds; default for...
- `Rules { get; init; } -> List<ArsenalRule>` — The rules to write: new ones, or changes to the base arsenal's.

## AttackControl — Overrides one creature's attack choice.
- `Allow(params int[] indexes) -> void` — The game picks with its own rules, among these indexes only (0 to 31).
- `Clear() -> void` — Drops this mod's override.
- `Force(Guid attack) -> void` — Forces an attack by GUID, in the arsenal the creature reads now.
- `Force(int index) -> void` — Whenever the creature attacks, it starts this one, past its style, range, cooldown and constraints.
- `Force(string name) -> void` — Forces the calling mod's attack by name, in the arsenal the creature reads now.
- `Natural() -> void` — The game chooses as it does without an override, and an arsenal with `ArsenalSpec.PickAttack` stops waiting.

## CircleDirection `0.2.82` — Which of the game's two ways round a creature circles.
enum: Left, Right

## CircleOrder `0.2.82` — A circle for a creature to fly (or walk), for `CreatureRef.Circle`.
- `Around { get; init; } -> EntityId` — A living entity to circle (a player, a creature): the centre follows it.
- `Center { get; init; } -> WorldPosition` — The place to circle.
- `Direction { get; init; } -> CircleDirection?` — Which way round.
- `DisplayName { get; } -> string` — What the order does, in plain English (never null or empty).
- `Height { get; init; } -> float?` — Metres above the centre.
- `HoldFire { get; init; } -> bool` — True: it leaves its fight (after the attack it is in) and starts none while the order holds.
- `static Of(EntityId target) -> CircleOrder` — A circle round a living entity, which the centre follows.
- `static Of(WorldPosition center) -> CircleOrder` — A circle round a place.
- `Radius { get; init; } -> float?` — Metres from the centre, 0 or more.

## CirclePhase `0.2.82` — What a circle order is doing.
enum: None, Circling, Fighting, Waiting

## CircleResult `0.2.82` — Whether `CreatureRef.Circle` took the order, and when not, why, in words.
- `CircleResult(bool Ok, string? Reason)`
- `DisplayName { get; } -> string` — The answer in plain English (never null or empty).
- `Ok { get; init; } -> bool` — The order is on the creature.
- `Reason { get; init; } -> string?` — Why it was refused; null when it was taken.

## CircleState `0.2.82` — A creature's circle as it is now, ordered or its own (`CreatureRef.Circling`).
- `CircleState(CirclePhase Phase, bool CirclingNow, WorldPosition Center, EntityId Around, float Radius, float Height, CircleDirection Direction, bool Flying, bool FightUsesCircle, bool HoldingFire, bool TargetLost, EnemyState State, string Detail, bool Mine)`
- `Around { get; init; } -> EntityId` — The entity the order follows, or none.
- `Center { get; init; } -> WorldPosition` — The circle's centre.
- `CirclingNow { get; init; } -> bool` — Its AI is in the Circling state, ordered or by itself.
- `Detail { get; init; } -> string` — In words why it waits, or empty.
- `Direction { get; init; } -> CircleDirection` — Which way round.
- `DisplayName { get; } -> string` — The circle in plain English (never null or empty).
- `FightUsesCircle { get; init; } -> bool` — Its template fights from the circle.
- `Flying { get; init; } -> bool` — It is in the air.
- `Height { get; init; } -> float` — Metres above the centre.
- `HoldingFire { get; init; } -> bool` — The order holds fire.
- `Mine { get; init; } -> bool` — The order is the calling mod's.
- `Phase { get; init; } -> CirclePhase` — What the order on it is doing.
- `Radius { get; init; } -> float` — Metres from the centre.
- `State { get; init; } -> EnemyState` — The game's AI state.
- `TargetLost { get; init; } -> bool` — The entity it circles is gone: the last known place stays the centre.

## ControlledTargetInfo `1.0.0` — What a creature holds through `CreatureCommands.ControlTarget`, as `CreatureRef.ControlledTarget` reads it: the target the game's `ControlCombatTarget` names now, or...
- `Creature { get; init; } -> EntityId` — The controller: the creature that holds `ControlledTargetInfo.Target`.
- `DisplayName { get; init; } -> string` — The name players see for `ControlledTargetInfo.Target` (its `EntityInfo.DisplayName` at the read), else a name made...
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `ControlledTargetInfo.DisplayName` comes from.
- `Pending { get; init; } -> bool` — True when the hold is a ControlTarget the game's field does not show yet: the game reads the command in the sim step...
- `Target { get; init; } -> EntityId` — The held target, as ControlTarget took it.

## CreatureAdminCommands — The `/creature` command tree (admins only; permission node `kiln.command.creature`).
- `static Register() -> CommandRegistration` — Asks for `/creature` on behalf of the calling mod.

## CreatureChangedEvent `0.2.2` — A mod changed one creature through Kiln.Creatures: a `CreatureRef` value (level, faction, scale, home, a resistance, loot, features), its AI switch, phase or held...
- `Entity { get; } -> EntityId` — The creature.
- `Origin { get; } -> string` — The id of the mod that made the change ("" outside mod code).
- `What { get; } -> string` — What was changed: the value's name as `CreatureRef` has it (`Level`, `Faction`, `Home`, ...), `AiEnabled`, `Phase`...

## CreatureCommands — Commands for one creature, sent as the game's own events in the next sim step.
- `Attack(EntityId target, float threat = 1000) -> void` — "Attack that": adds threat on the target (AddThreatTargetEvent; the threat system picks it).
- `ControlTarget(EntityId target) -> void` — Makes this creature the controller of `target` for a short hold: the game's `RegisterControlledCombatTargetEvent`...
- `Guard(EntityId target) -> void` — Guard (follow and protect) an entity, a player for companions: the game's StartGuardingEvent (its Guard state walks...
- `Guard(EntityId target, GuardOptions options) -> void` — Guard with explicit options (`GuardOptions.EventOnly` = only the game's event).
- `Heal(float seconds = 3) -> void` — Restore health over `seconds` (RestoreEnemyHealthEvent).
- `MoveTo(WorldPosition position) -> void` — Move toward a position: its home zone moves there (roaming / return home walk it over).
- `Stay() -> void` — Stay here: stops guarding whom it guards and sets its home to where it stands.
- `StopGuarding(EntityId target) -> void` — Stop guarding (StopGuardingEvent, sent again until the game cleared it); ends Kiln's guard order (its home goes back).

## CreatureFlags — Template flags from the catalog.
enum: None, Boss, Phases, Saved, GuardsPlayer, Ally, Weakspot, BossHealthBar, Catalog, Loaded, Runtime

## CreatureInfo — A snapshot of one creature (`CreatureRef.Inspect`).
- `CreatureInfo(EntityId Entity, Guid Template, string TemplateName, CreatureKind Kind, bool HasAi, EnemyState State, byte AwarenessState, float Awareness, Faction Faction, int Level, int LevelMax, int Health, int HealthMax, float Scale, float XpFactor, float SpeedFactor, float DamageMultiplier, EnemyFeatures TemplateFeatures, EnemyFeatures EnabledFeatures, EnemyFeatures DisabledFeatures, EntityId Target, EntityId Guard, WorldPosition Home, Guid LootLabels, int LootSlotsMin, int LootSlotsMax, bool LootDisabled, bool Dead, bool Ready, bool ForcedReady, int Layers, int PrivateCopies)`
- `Awareness { get; init; } -> float` — The creature's awareness value (the `awareness` of its `NetworkEnemy` state).
- `AwarenessState { get; init; } -> byte` — The game's awareness level of the creature (the `awarenessState` of its `NetworkEnemy` state, as a raw byte).
- `DamageMultiplier { get; init; } -> float` — The multiplier of its damage (`DamageMod_Multiplier`, `CreatureRef.DamageFactor`).
- `Dead { get; init; } -> bool` — The actor's dead bit is set.
- `DisabledFeatures { get; init; } -> EnemyFeatures` — Features switched off for this one entity.
- `DisplayName { get; } -> string` `0.2.32` — The name players see for the creature, never null or empty (since 0.2.0-dev.31.35): its template's...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.32` — Where `CreatureInfo.DisplayName` comes from.
- `EnabledFeatures { get; init; } -> EnemyFeatures` — Features switched on for this one entity, on top of the template's.
- `Entity { get; init; } -> EntityId` — The creature's entity.
- `Faction { get; init; } -> Faction` — Its faction now (`Faction.None` when it has none).
- `ForcedReady { get; init; } -> bool` — The lab readiness switch holds this entity ready (`CreatureRef.ForceReady`, a lab-only switch).
- `Guard { get; init; } -> EntityId` — The entity it guards (`guardEntityId`); `EntityId.None` when it guards none.
- `HasAi { get; init; } -> bool` — The entity has enemy AI state.
- `Health { get; init; } -> int` — Its health now.
- `HealthMax { get; init; } -> int` — Its maximum health.
- `Home { get; init; } -> WorldPosition` — Its home zone position: where it roams around and returns to.
- `Kind { get; init; } -> CreatureKind` — The kind of its template (`CreatureKind.None` when unknown).
- `Layers { get; init; } -> int` — How many values mods changed on this entity.
- `Level { get; init; } -> int` — Its level now.
- `LevelMax { get; init; } -> int` — The maximum level it can have.
- `LootDisabled { get; init; } -> bool` — Random loot is switched off.
- `LootLabels { get; init; } -> Guid` — The GUID of the loot label collection its drops are rolled from.
- `LootSlotsMax { get; init; } -> int` — How many loot slots are rolled at most.
- `LootSlotsMin { get; init; } -> int` — How many loot slots are rolled at least.
- `PrivateCopies { get; init; } -> int` — How many private template copies the entity reads (`CreatureRef.Ai`).
- `Ready { get; init; } -> bool` — The actor is ready for gameplay: the game sets this near players.
- `Scale { get; init; } -> float` — Its uniform scale (`CreatureRef.Scale`).
- `SpeedFactor { get; init; } -> float` — The factor on its movement speeds (`CreatureRef.SpeedFactor`).
- `State { get; init; } -> EnemyState` — The enemy AI's state (`EnemyState.Invalid` without enemy AI).
- `Target { get; init; } -> EntityId` — Its combat target (`SelectedTargets[0]`); `EntityId.None` when it has none.
- `Template { get; init; } -> Guid` — The GUID of its template.
- `TemplateFeatures { get; init; } -> EnemyFeatures` — The enemy AI features its template has.
- `TemplateName { get; init; } -> string` — The template's name ("" when Kiln does not know it).
- `XpFactor { get; init; } -> float` — The XP factor of a kill (`CreatureRef.XpFactor`).

## CreatureKind — What a creature template is (by the AI program its entities run).
enum: None, Enemy, Wildlife, Animal, Villager

## CreatureNoiseInfo `1.0.0` — The last noise an `enemy01` creature heard, read from its `DynamicEnemy01BehaviorState` via `CreatureRef.LastNoise`.
- `Creature { get; init; } -> EntityId` — The creature that heard the noise.
- `DisplayName { get; init; } -> string` — Plain-English label for this heard noise (never null or empty).
- `IsLatestSuspicion { get; init; } -> bool` — True when a noise is the most recent suspicious event recorded in `awarenessData` (false if a later attacker...
- `Position { get; init; } -> WorldPosition` — World position of the last noise this creature heard (`lastNoisePosition`), in metres.
- `ReactPosition { get; init; } -> WorldPosition?` — Position the creature turned or reacted to (`reactToNoisePosition`), or null when none is recorded.
- `Source { get; init; } -> EntityId` — Who made the noise (`noiseEntityId`), or `EntityId.None` when anonymous, unset, or no longer in the world.

## CreatureRank `0.2.71` — What a creature is for the elite and boss values of a block's damage (`DamageBlock.Elite` and `Boss`) and a status's `"stunImmune": "elite"`: `CreatureRanks.Of`...
enum: Ordinary, Elite, Boss

## CreatureRanks `0.2.56` — Which creature templates are elites.
- `static AddElite(string pattern) -> IDisposable` — Counts the templates named like `pattern` as elites, until the returned handle is disposed or the mod unloads.
- `static AddNotElite(string pattern) -> IDisposable` — Counts the templates named like `pattern` as no elites, whatever the rule says, until the returned handle is...
- `static DisplayName(this CreatureRank rank) -> string` `0.2.71` — The rank's name for players, in English, never null or empty ("Ordinary", "Elite", "Boss").
- `static IsElite(CreatureTemplate template) -> bool` — Whether `template` is an elite: the mods' `CreatureRanks.AddNotElite` patterns say no, their...
- `static Of(CreatureTemplate template) -> CreatureRank` `0.2.71` — What a creature of `template` is: `CreatureRank.Boss` when the template has the game's `Boss` component...
- `static Of(EntityId entity) -> CreatureRank?` `0.2.71` — What `entity` is for the elite and boss values of a block's damage (`DamageBlock.Elite`, `Boss`), read as a hit...

## CreatureRef — One creature or NPC.
- `Ai { get; } -> AiAccess` — Private template settings of this one creature (Enemy01BehaviorState by default).
- `AiEnabled { get; set; } -> bool` — The game's AI switch for this creature, as a layer of the calling mod: off while any mod wants it off, back on when...
- `Arsenal { get; set; } -> Guid` — The arsenal (attacks and behaviour rules) its enemy AI uses.
- `Attacks { get; } -> AttackControl` — Overrides the creature's attack choice, on every path the game starts an attack by.
- `Circle(CircleOrder order) -> CircleResult` `0.2.82` — Orders the creature to circle a place or a living entity: the game's own circling, which the Young Dragon and other...
- `Circling { get; } -> CircleState?` `0.2.82` — The creature's circle now, ordered or its own, or null when it is gone or has no enemy AI.
- `Command { get; } -> CreatureCommands` — Commands sent as the game's own events (applied in the next sim step).
- `ControlledTarget { get; } -> ControlledTargetInfo?` `1.0.0` — The target this creature holds through `CreatureCommands.ControlTarget`, or null when it holds none.
- `DamageFactor { get; set; } -> float` — Damage multiplier (DamageMod_Multiplier; DamageMod = base * multiplier + adder).
- `Entity { get; } -> EntityId` — The creature's entity.
- `Exists { get; } -> bool` — The entity exists now.
- `Faction { get; set; } -> Faction` — Faction: who it fights.
- `Features { get; } -> CreatureRef.FeatureAccess` — Enemy AI feature switches (per entity, on top of the template's).
- `FlyTo(WorldPosition place, bool holdFire = true) -> CircleResult` `0.2.82` — Flies the creature to a place and keeps it there: a circle of half a metre, level with the place, without attacks...
- `Footing { get; } -> BodyFooting` `0.2.80` — What carries this creature right now: `Creatures.FootingOf` of it.
- `ForgetTarget(EntityId target) -> void` `0.2.60` — He forgets `target`: the game's own reset of what a creature holds against an entity, done in the coming step.
- `Home { get; set; } -> WorldPosition` — Where it roams around and returns to (the AI's home zone centre).
- `Inspect() -> CreatureInfo?` — A full snapshot, or null when the entity does not exist.
- `LastNoise { get; } -> CreatureNoiseInfo?` `1.0.0` — The last noise this creature heard (`DynamicEnemy01BehaviorState`), or null when it has heard none, does not run...
- `Level { get; set; } -> int` — Level (1..its level max).
- `Loot { get; } -> CreatureRef.LootAccess` — Loot labels, slots, the random-loot switch, and the level, node and tier of its death loot.
- `Model { get; set; } -> GameModelRef` `0.2.74` — The model the creature is drawn with, as the server tells everyone: a mod's choice, or else its template's own...
- `Phase { get; } -> uint` — The creature's phase as a rule's `Is.InPhase` sees it: FNV-1a of the phase's GUID, 0 for none.
- `PreferTarget(EntityId target, double seconds = 5, float threat = 5000) -> void` — Holds `target` as the creature's combat target for `seconds`, then the game chooses again: it sends the game's...
- `ReleaseTarget() -> void` — Lets go of a target held with `CreatureRef.PreferTarget`: the game chooses again.
- `Reset() -> int` — Drops everything the calling mod changed on this creature (values, AI overrides, its attack override, AI switch and...
- `Resistance { get; } -> CreatureRef.ResistanceAccess` — Damage susceptibility per kind (1 = normal, 0 = immune, 2 = double).
- `Scale { get; set; } -> float` — Uniform scale (ScaleComponent and the transform's scale).
- `SetPhase(Guid phase) -> void` — Sets the phase by GUID.
- `SetPhase(string name) -> void` — Sets the phase by name (see `Is.InPhase`).
- `SpeedFactor { get; set; } -> float` — Factor on all movement speeds against the values before the first change (1 = unchanged).
- `State { get; } -> EnemyState` — The enemy AI state (Invalid without enemy AI).
- `StopCircling() -> bool` `0.2.82` — Ends this mod's circle order: the creature's own circle and switches come back and its AI goes on as it likes.
- `Target { get; } -> EntityId` — The AI's current target (SelectedTargets[0]); None when it has none.
- `Template { get; } -> CreatureTemplate?` — Its catalog template (null for non-creatures).
- `TopSpeed { get; set; } -> float?` `0.2.80` — The fastest this creature goes over the ground, in metres a second; null when no mod has set one.
- `VisibilityRange { get; } -> float` `0.2.80` — The live horizontal replication visibility range of this creature on the server, in metres: 100 for a normal...
- `VisibilityRangeInfo { get; } -> CreatureVisibilityRange?` `0.2.80` — Full live visibility-range details for this creature (effective metres, custom setting, source, template GUID, and...
- `XpFactor { get; set; } -> float` — XP factor of a kill (ExperienceSource.xpMod; 1 = the template's).

## CreatureRef.FeatureAccess — The enemy AI feature switches of one creature (`CreatureRef.Features`).
- `Disable(EnemyFeatures f) -> void` — Switches features off for this entity (e.g. FleeHome | ReturnHome: never runs home).
- `Disabled { get; } -> EnemyFeatures` — The features switched off for this entity, against its template (see `FeatureAccess.Enabled`).
- `Enable(EnemyFeatures f) -> void` — Switches features on for this entity (the calling mod's layer; layers of several mods combine).
- `Enabled { get; } -> EnemyFeatures` — The features this entity has on top of / against its template (per-entity masks).
- `Reset() -> void` — Drops the calling mod's feature changes.

## CreatureRef.LootAccess — The loot of one creature (`CreatureRef.Loot`): its random loot, and what its death loot fills with.
- `Disabled { get; set; } -> bool` — No random loot (the game's own switch, `RandomLoot.disableRandomLoot`).
- `Labels { get; set; } -> Guid` — RandomLoot.defaultLabels: the loot label collection its drops are rolled from.
- `Level { get; set; } -> int?` `0.2.56` — The level its death loot fills at, or null for the game's (the container takes the creature's level as it appears)...
- `Node { get; set; } -> uint?` `0.2.56` — The scene loot node its death loot rolls with, or null for the game's: the place whose random-loot table...
- `Slots { get; set; } -> (int Min, int Max)` — How many loot slots are rolled (min, max).
- `Tier { get; set; } -> int?` `0.2.56` — The tier its death loot drops, or null for the game's (the area's): tier N is the N-th group of the container's drop...

## CreatureRef.ResistanceAccess — Damage susceptibility of one creature, per `DamageKind` (`CreatureRef.Resistance`).
- `Reset(DamageKind kind) -> void` — Drops the calling mod's change of one kind.
- `this[DamageKind kind] { get; set; } -> float` — The creature's susceptibility to this kind of damage: 1 = normal damage taken, 0 = immune, 2 = double.

## Creatures — What one creature or NPC is and does at runtime, server-authoritative: the creature catalog, per-creature values (level, faction, scale, resistances, speed, damage...
- `static AiFields(string component = "Enemy01BehaviorState") -> string` — The JSON field list of a template component ("Enemy01BehaviorState", "Aggro", "EnemyScaling", ...) from the game's...
- `static ApplyJson(string sectionJson, string owner, string source = "") -> CreaturesPackReport` — Applies a "creatures" section...
- `static Available { get; } -> bool` — True when kiln.creatures is loaded on this build (capability `kiln.creatures`).
- `const DefaultNoiseAwareness = 0.1 -> float` `1.0.0` — The game's default awareness added by a noise event (0.1).
- `static FootingOf(EntityId body) -> BodyFooting` `0.2.80` — What carries a body right now: the ground, nothing, or water.
- `static GuardOrders { get; } -> IReadOnlyList<GuardOrder>` — The guard orders Kiln keeps now (guards commanded with `CreatureCommands.Guard`).
- `static MakeNoise(WorldPosition position, float range, EntityId source = default(EntityId), float awareness = 0.1, bool sneaking = false) -> void` `1.0.0` — Emits a game noise event (`keen::ecs::NoiseEvent`) at `position` audible up to `range` metres (before each...
- `static Near(WorldPosition center, double radius, CreatureKind? kind = null) -> IReadOnlyList<EntityId>` — Creatures (enemy AI, villagers and animals of the catalog) within `radius` metres of `center`, nearest first.
- `static Of(EntityId entity) -> CreatureRef` — A handle on one creature (any entity id; check `CreatureRef.Exists`).
- `static RefreshCopies(EntityId entity = default(EntityId)) -> int` — Rebuilds private AI copies from the shared template data (all entities, or one) and re-applies the overrides...
- `static RevertJson(string owner, string? source = null) -> int` — Removes what `owner` added (one source, or all of them; all also reverts the changes its variants made to live...
- `static Spawn(string variantOrTemplate, WorldPosition position, float yawDegrees = 0, CreatureSpawnOptions? options = null) -> Task<EntityId>` — Spawns a variant (by id) or a plain template (by name/GUID) and applies the variant's overrides in the same step...
- `static Status { get; } -> CreaturesStatus?` — What works on this build (null when unavailable).
- `static Template(Guid id) -> CreatureTemplate?` — A catalog template by GUID; null if it is not a creature/NPC template.
- `static Template(string nameOrGuid) -> CreatureTemplate?` — A catalog template by name ("Enemy_Vukah_Melee"), display name ("Vukah") or GUID text; null if none.
- `static Templates { get; } -> IReadOnlyList<CreatureTemplate>` — Every creature/NPC template Kiln knows (enemy AI, wildlife, animals, villagers), sorted by name.

## CreaturesPackReport — What `Creatures.ApplyJson` did.
- `CreaturesPackReport(int Applied, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)`
- `Applied { get; init; } -> int` — How many variants, arsenals and spawn rules the section added.
- `Errors { get; init; } -> IReadOnlyList<string>` — What the section could not add, one message per entry (or one for a section that is not valid JSON).
- `Ok { get; } -> bool` — The section applied without errors (`CreaturesPackReport.Errors` is empty).
- `Warnings { get; init; } -> IReadOnlyList<string>` — Things the section had that were ignored, such as an unknown key.

## CreatureSpawnOptions — Options for `Creatures.Spawn`.
- `DespawnOnUnload { get; init; } -> bool` — Destroy the creature when the spawning mod unloads (default true; false leaves it, with the variant's changes reverted).
- `Flags { get; init; } -> SpawnFlags` — Spawn behaviour switches, passed to the spawn (`SpawnOptions.Flags`).
- `Model { get; init; } -> GameModelRef` `0.2.74` — The model the creature is drawn with from the start (`CreatureRef.Model`, as a layer of the spawning mod)...
- `Tag { get; init; } -> string?` — A label stored with the tracked spawn record (`SpawnOptions.Tag`), so cleanup can select by it.

## CreatureSpawnRule — A natural-spawn rule: creatures of `CreatureSpawnRule.Template` that random spawners create become `CreatureSpawnRule.Variant` with `CreatureSpawnRule.Chance`.
- `CreatureSpawnRule(string Template, string Variant, double Chance = 1, bool NightOnly = false, bool DayOnly = false)`
- `Chance { get; init; } -> double` — The chance of the replacement, 0 to 1 (a rule outside that range is refused).
- `DayOnly { get; init; } -> bool` — The rule applies by day only.
- `NightOnly { get; init; } -> bool` — The rule applies at night only.
- `Template { get; init; } -> string` — The template the spawners create: its name, display name or GUID text.
- `Variant { get; init; } -> string` — The id of the registered variant that replaces it.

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
