# Creatures (Kiln.Creatures): part 1 of 2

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

## CreatureMove `1.0.0` — One creature on its way along points (`CreatureRef.MoveAlong`).
- `Cancel() -> bool` — Ends the move here: the creature is the game's again.
- `Completion { get; } -> Task<MoveEnd>` — Completes when the move ends, with how it ended.
- `Creature { get; } -> EntityId` — The creature that moves.
- `Ended { get; } -> bool` — Whether the move is over.
- `Next { get; } -> int` — The index in `CreatureMove.Points` it is on its way to.
- `Options { get; } -> MoveAlongOptions` — How it moves.
- `Points { get; } -> IReadOnlyList<WorldPosition>` — The points it goes along.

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
- `HoldThreat(EntityId target) -> ThreatHoldResult` `1.0.0` — Gives the creature an entry for `target` in its threat memory, for a target it does not know of: one too far away or...
- `Home { get; set; } -> WorldPosition` — Where it roams around and returns to (the AI's home zone centre).
- `Inspect() -> CreatureInfo?` — A full snapshot, or null when the entity does not exist.
- `LastNoise { get; } -> CreatureNoiseInfo?` `1.0.0` — The last noise this creature heard (`DynamicEnemy01BehaviorState`), or null when it has heard none, does not run...
- `Level { get; set; } -> int` — Level (1..its level max).
- `Loot { get; } -> CreatureRef.LootAccess` — Loot labels, slots, the random-loot switch, and the level, node and tier of its death loot.
- `Model { get; set; } -> GameModelRef` `0.2.74` — The model the creature is drawn with, as the server tells everyone: a mod's choice, or else its template's own...
- `Move { get; } -> CreatureMove?` `1.0.0` — The move this creature is on (`CreatureRef.MoveAlong`), whichever mod began it, or null.
- `MoveAlong(IEnumerable<WorldPosition> points, MoveAlongOptions? options = null) -> MoveAlongResult` `1.0.0` — Sends an enemy along 1 to 16 points on foot, by the game's own path finding, and then hands it back to the game.
- `Phase { get; } -> uint` — The creature's phase as a rule's `Is.InPhase` sees it: FNV-1a of the phase's GUID, 0 for none.
- `PreferTarget(EntityId target, double seconds = 5, float threat = 5000) -> void` — Holds `target` as the creature's combat target for `seconds`, then the game chooses again: it sends the game's...
- `ReleaseTarget() -> void` — Lets go of a target held with `CreatureRef.PreferTarget`: the game chooses again.
- `ReleaseThreat(EntityId target) -> ThreatHoldResult` `1.0.0` — Clears the entry `CreatureRef.HoldThreat` wrote for `target`.
- `Reset() -> int` — Drops everything the calling mod changed on this creature (values, AI overrides, its attack override, AI switch and...
- `Resistance { get; } -> CreatureRef.ResistanceAccess` — Damage susceptibility per kind (1 = normal, 0 = immune, 2 = double).
- `Rouse() -> RouseResult` `1.0.0` — Puts a creature at rest into its fight: one that is idle, asleep, roaming, on patrol, on its way home or guarding...
- `Scale { get; set; } -> float` — Uniform scale (ScaleComponent and the transform's scale).
- `SetPhase(Guid phase) -> void` — Sets the phase by GUID.
- `SetPhase(string name) -> void` — Sets the phase by name (see `Is.InPhase`).
- `Settle() -> RouseResult` `1.0.0` — Ends the fight of a creature that has nobody left to fight: from `EnemyState.Combat` to `EnemyState.Idle`, never...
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
