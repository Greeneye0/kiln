# Taming (Kiln.Taming)

## AnimalProduce `0.2.56` — Farm-animal produce: the game's own refill of milk, wool, eggs and the like into a tamed animal's inventory (and of fruit into a player-planted fruit tree), as mechanism.
- `static All(ProducerKinds kinds = ProducerKinds.TamedAnimals) -> IReadOnlyList<ProduceState>` — Every producer in the loaded world of `kinds` (default: tamed animals).
- `static Available { get; } -> bool` — True when produce can be read and driven here (`AnimalProduce.Capability` is on).
- `const Capability = "taming.produce" -> string` — The capability: `"taming.produce"`.
- `static Read(EntityId entity) -> ProduceState?` — One producer now; null when the entity has no refill (no producer, or gone).
- `static ResetCycle(EntityId entity) -> void` — Takes the calling mod's own cycle of the producer off (it reads its template's again, or another mod's).
- `static ResetTemplate(Guid template) -> bool` — Takes the calling mod's edits of a template's produce off (cycle and items).
- `static SetCycle(EntityId entity, TimeSpan cycle) -> void` — Gives the producer a cycle of its own (the calling mod's layer; other producers of its template keep the template's).
- `static SetTemplateCycle(Guid template, TimeSpan cycle) -> void` — Sets the cycle of every producer of a template that has no cycle of its own, from each one's next cycle (the game...
- `static SetTemplateItem(Guid template, int index, ItemId? item = null, int? perCycle = null, int? max = null) -> void` — Changes one item of a template's produce (the calling mod's layer): what it is, how many a cycle adds, the most a...
- `static SetTimeLeft(EntityId entity, TimeSpan left) -> bool` — Sets the time to the producer's next refill, as the game counts it (the building block of a speed rule of your own...
- `static Template(Guid template) -> ProduceTemplate?` — A template's produce (its cycle and items, as the game reads them now); null when the template has none.

## FeedStep `0.2.33` — Feed: `Count` of a plain-stack item from the slot the player selected (exact, no search).
- `FeedStep(ItemId Item, int Count = 1)`
- `Count { get; init; } -> int` — How many to take: 1 to 999.
- `Item { get; init; } -> ItemId` — The item, as a resolved `ItemId` (a game item of the items registry, or a mod's own item).
- `override Kind { get; } -> string`

## NativeBaitEatenEvent `0.2.33` — An animal finished a bait.
- `Bait { get; } -> EntityId` — The bait it ate (gone now).
- `Counted { get; } -> bool` — True when the bait went with a step (a petting); false when it was eaten without one.
- `Creature { get; } -> EntityId` — The animal.

## NativeStep `0.2.33` — The game's own step(s), counted by the game (a player petting the target while it eats its favourite bait; docs/re/taming.md): the step applies once the target's...
- `NativeStep(int Steps = 1)`
- `override Kind { get; } -> string`
- `Steps { get; init; } -> int` — How many of the game's steps this step waits for: 1 to 255.

## NativeStepResult `0.2.33` — The result of `NativeTaming.PetStep`.
- `NativeStepResult(bool Ok, string? Reason)`
- `Ok { get; init; } -> bool` — The animal's pet sequence started while it eats its bait; the game counts the step 3.75 s in on this build...
- `Reason { get; init; } -> string?` — Why not, in words for a log: its first word is `NativeStepResult.Refusal`.
- `Refusal { get; } -> TamingRefusal` — Why not, as a value (`TamingRefusal.NotWild`, `TamingRefusal.NotEating`, ...): `TamingRefusal.None` when...

## NativeTamedEvent `0.2.33` — The game tamed an animal (it became a farm animal with IsTame).
- `Creature { get; } -> EntityId` — The animal (the same entity, now a farm animal).
- `CreatureId { get; } -> string?` — The animal's Kiln id (`NativeTamingState.CreatureId`).
- `Steps { get; } -> int` — The steps it took.
- `StepsBy { get; } -> IReadOnlyList<PlayerRef>` — Every player Kiln saw make a counted step of it, in the order of their first step (the steps of one world session...
- `TamedBy { get; } -> PlayerRef?` — Who made the step that tamed it (`NativeTamingState.TamedBy`); null when unknown.

## NativeTamedOutcome `0.2.33` — What becomes of an animal the game tamed, as a mod's `NativeTamingHook` decides.
enum: Keep, Remove

## NativeTaming `0.2.33` — The game's own taming as mechanism: a wild animal eats a bait of its favourite food and is petted while it eats; each petting is one step, and at its required steps...
- `static Available { get; } -> bool` — True when the game's taming can be read and driven here (the capability `NativeTaming.Capability` is on).
- `const BaitCapability = "taming.native_bait" -> string` — The capability of `NativeTaming.PlaceBait`: a bait Kiln places that the game senses.
- `const Capability = "taming.native" -> string` — The capability of reading and driving the game's taming: `"taming.native"`.
- `static Hook(string creature, NativeTamingHook hook) -> IDisposable` — Hooks the game's own taming of `creature` (a mod's creature block, `my-mod:fox`, or a creatures registry id...
- `const ObserveCapability = "taming.native_observe" -> string` — The capability of who made a step (`NativeTamingProgressEvent.By`, `NativeTamingState.TamedBy`): the game's own...
- `static PetStep(EntityId creature) -> NativeStepResult` `1.0.0` — One step of the game's taming, made by the server: the animal plays its own synced pet sequence, the one a player's...
- `static PetStep(EntityId creature, PlayerRef by) -> NativeStepResult` — `NativeTaming.PetStep` made on behalf of `by`: the step the game counts from it is `by`'s...
- `static PlaceBait(EntityId creature, WorldPosition? at = null, double distance = 2.5) -> Task<EntityId>` `1.0.0` — Places the animal's own favourite bait (its template's, as the player's bait item places it) at `at`, or `distance`...
- `static Read(EntityId creature) -> NativeTamingState?` — The animal's taming now; null when it is no wild animal (no DynamicWildlife: a farm animal that never was wild, any...

## NativeTamingCause `0.2.33` — Why the game's taming progress of an animal changed.
enum: Step, Startle, Other

## NativeTamingHook `0.2.33` — A mod's hook on the game's own taming of its creatures (`NativeTaming.Hook`): called on the tick thread after the matching event was posted.
- `BaitEaten { get; init; } -> Action<NativeBaitEatenEvent>?` — The animal finished a bait.
- `Progress { get; init; } -> Action<NativeTamingProgressEvent>?` — A step was counted (or progress fell): the event, with who made it.
- `Tamed { get; init; } -> Func<NativeTamedEvent, NativeTamedOutcome>?` — The game tamed it: what becomes of the farm animal.

## NativeTamingPhase `0.2.33` — Where a wild animal is in the game's taming.
enum: Wild, PursuingBait, EatingBait, Tamed, Dead

## NativeTamingProgressEvent `0.2.33` — An animal's taming progress changed in the game.
- `After { get; } -> int` — Its progress now, in the game's steps (`NativeTamingProgressEvent.Required` is the number that tames it).
- `Before { get; } -> int` — Its progress before the change, in the game's steps.
- `By { get; } -> PlayerRef?` — A step (`NativeTamingCause.Step`): the player whose petting the game counted, as its own state named them...
- `Cause { get; } -> NativeTamingCause` — Why the progress changed: a step, a startle, or something else.
- `Creature { get; } -> EntityId` — The wild animal whose taming progress changed.
- `CreatureId { get; } -> string?` — The animal's Kiln id (`NativeTamingState.CreatureId`).
- `Required { get; } -> int` — Steps to the farm transformation.

## NativeTamingState `0.2.33` — One animal's taming as the game has it now.
- `NativeTamingState(EntityId Creature, bool Tameable, int Progress, int Required, NativeTamingPhase Phase, EntityId Bait, Guid BaitTemplate, double SensorRangeMeters, TimeSpan EatDuration)`
- `Bait { get; init; } -> EntityId` — The bait it is after or eating; none otherwise.
- `BaitTemplate { get; init; } -> Guid` — Its favourite bait's template (what `NativeTaming.PlaceBait` places); empty when it has none.
- `Creature { get; init; } -> EntityId` — The animal.
- `CreatureId { get; init; } -> string?` — The animal's Kiln id: a mod's creature block (`my-mod:fox`) when it is one, else its creatures registry id...
- `EatDuration { get; init; } -> TimeSpan` — How long it eats one bait (a petting must start before it is done).
- `LastStepBy { get; init; } -> PlayerRef?` — Who made its latest counted step, as `NativeTamingState.TamedBy` reads it; null when unknown.
- `Phase { get; init; } -> NativeTamingPhase` — Where it is.
- `Progress { get; init; } -> int` — Steps so far (the game's byte; it never goes above `Required`).
- `RawState { get; init; } -> int` — The game's raw state byte (wildlife::State), for logs.
- `Required { get; init; } -> int` — Steps to the farm transformation (its template's).
- `SensorRangeMeters { get; init; } -> double` — How far it senses a bait.
- `Tameable { get; init; } -> bool` — Its template allows taming (the Wildlife template's Tameable feature).
- `TamedBy { get; init; } -> PlayerRef?` — Who made the step that tamed it (the last counted step before the farm transformation): the player the game's own...

## ProduceItem `0.2.56` — One item a producer yields: `PerCycle` of it at the end of each cycle, until it holds `Max`.
- `ProduceItem(ItemId Item, int PerCycle, int Max)`
- `DisplayName { get; } -> string` — The item's name for players, never null or empty (the game's text, Kiln's catalog, or one made from its id).
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `ProduceItem.DisplayName` comes from.
- `Item { get; init; } -> ItemId` — The item.
- `Max { get; init; } -> int` — The most the producer holds of it: the game adds only up to this many (0: no limit).
- `PerCycle { get; init; } -> int` — How many the game adds at the end of a cycle (the template's refill count).
- `Stored { get; init; } -> int?` — How many of it the producer holds now (all its inventory slots); null in a template's list and when its inventory...

## ProducerKinds `0.2.56` — Which producers `AnimalProduce.All` lists.
enum: None, TamedAnimals, WildAnimals, Other, All, Animals

## ProduceState `0.2.56` — One producer as the game has it now (`AnimalProduce.Read`).
- `ProduceState(EntityId Entity, Guid Template, TimeSpan Cycle, TimeSpan TimeLeft, IReadOnlyList<ProduceItem> Items)`
- `Cycle { get; init; } -> TimeSpan` — The time between two refills this producer reads: its own cycle (`AnimalProduce.SetCycle`) or its template's.
- `DisplayName { get; init; } -> string` — Its name for players, never null or empty (its template's).
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `ProduceState.DisplayName` comes from.
- `Due { get; } -> bool` — True when the refill is due or waiting for room (`ProduceState.TimeLeft` is zero or less).
- `Entity { get; init; } -> EntityId` — The producer.
- `IsAnimal { get; init; } -> bool` — An animal, tamed or wild (false for a fruit tree or a chest).
- `IsTamed { get; init; } -> bool` — A tamed animal (the game's farm animal, `IsTame`).
- `Items { get; init; } -> IReadOnlyList<ProduceItem>` — What it yields at the end of a cycle (its template's list), with how many it holds now.
- `OwnCycle { get; init; } -> bool` — True when `ProduceState.Cycle` is this producer's own (some mod set it), not its template's.
- `Paused { get; init; } -> bool` — True while the game holds this producer's timer: an animal that is Unhappy or dead.
- `Position { get; init; } -> WorldPosition?` — Where it is; null when unknown.
- `ProducerKind { get; } -> ProducerKinds` — Which of `ProducerKinds` it is (exactly one flag).
- `Template { get; init; } -> Guid` — Its template (`Guid.Empty` when unknown).
- `TemplateCycle { get; init; } -> TimeSpan?` — Its template's cycle; null when it cannot be read here (kiln.gamedata is off).
- `TimeLeft { get; init; } -> TimeSpan` — Time to the next refill, as the game counts it now (what `AnimalProduce.SetTimeLeft` wrote too).

## ProduceTemplate `0.2.56` — A template's produce: what every producer of it yields and its cycle, as the game reads them now (with every mod's and pack's template edits).
- `ProduceTemplate(Guid Template, TimeSpan Cycle, IReadOnlyList<ProduceItem> Items)`
- `Cycle { get; init; } -> TimeSpan` — The time between two refills.
- `DisplayName { get; init; } -> string` — The template's name for players, never null or empty.
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `ProduceTemplate.DisplayName` comes from.
- `Items { get; init; } -> IReadOnlyList<ProduceItem>` — The items, in the game's order (the index `AnimalProduce.SetTemplateItem` takes).
- `Template { get; init; } -> Guid` — The template.

## TameAttemptId `0.2.33` — An attempt's id: random, never reused.
- `TameAttemptId()`
- `TameAttemptId(Guid Value)`
- `Value { get; init; } -> Guid` — The id's GUID.

## TamedEvent `0.2.33` — The target was tamed: the one ownership event of a Kiln taming (posted after Kiln.Pets' own `PetGrantedEvent` when the definition binds a pet).
- `Pet { get; } -> PetSnapshot?` — The pet the tame made (`TamingDefinition.Pet`), or null.

## Taming `0.2.33` — Kiln's taming steps: a server-authoritative attempt per target, its steps (feed, weaken, use a tool, the game's own native step) taken in order with exact costs and...
- `static Advance(PlayerRef player, TameAttemptId attempt, TamingRequest request, ItemSelection? selection = null) -> Task<TamingResult>` — Takes the attempt's next step: checks the request's token, the range, the target and the weaken threshold, asks the...
- `static Available { get; } -> bool` — True when attempts can run here: the capability `Taming.Capability` is on, which is while a server world runs.
- `static Begin(PlayerRef player, EntityRef target, string definition, TamingRequest request) -> Task<TamingResult>` — Starts an attempt of `definition` by `player` on `target`: the target is claimed (another attempt on it is `Busy`)...
- `static Cancel(PlayerRef player, TameAttemptId attempt, TamingRequest request) -> Task<TamingResult>` — Ends the attempt, named by its id: a request without a token (`TamingRequest.New()`) cancels from a stale view (a UI...
- `const Capability = "taming.steps" -> string` — The capability of Kiln's taming steps: `"taming.steps"`.
- `static Choices(PlayerRef player, TameAttemptId attempt) -> TamingChoicesResult` — The slots of the owner's inventories that can pay the next step, as selections the server read, with the token of...
- `static Define(TamingDefinition definition) -> TamingDefinitionResult` — Registers a taming as the calling mod's, and answers as `Pets.Define` does.
- `static DefineJson(string json) -> IReadOnlyList<TamingDefinitionResult>` — Reads tamings from JSON (one definition, or an array of them; docs/kiln/modding/taming.md) and registers each as...
- `static Definition(string id) -> TamingDefinition?` — The definition registered under `id`, or null.
- `static Definitions { get; } -> IReadOnlyList<TamingDefinition>` — Every registered definition, of every mod, in no particular order.
- `static Inspect(TameAttemptId attempt) -> TamingProgress?` — The attempt as it is now; null once it is gone (10 minutes of simulation after it closed).
- `static Retry(PlayerRef player, TameAttemptId attempt, TamingRequest request) -> Task<TamingResult>` — The cost-free retry of a deferred tame (`TamingState.AwaitingCommit`): checks again and binds, taking nothing.
- `const ServiceCapability = "kiln.taming" -> string` — The capability of Kiln.Taming itself: `"kiln.taming"`, on wherever the service is loaded.

## TamingAdvanceContext `0.2.33` — What `Taming.Advance` asks, as `TamingAdvancingEvent` shows it to handlers: the step, what it would cost and whether it would try the final tame.
- `TamingAdvanceContext(TamingProgress Before, Guid RequestId, TamingToken Token, int StepIndex, string StepKind, ItemSelection? Selection, int QuotedQuantity, int QuotedWear, bool WillTryFinalCommit)`
- `Before { get; init; } -> TamingProgress` — The attempt before the step.
- `QuotedQuantity { get; init; } -> int` — The items the step would take (a feed step); 0 otherwise.
- `QuotedWear { get; init; } -> int` — The durability the step would take (a tool step); 0 otherwise.
- `RequestId { get; init; } -> Guid` — The caller's request id.
- `Selection { get; init; } -> ItemSelection?` — The slot the player selected; null for a weaken or native step.
- `StepIndex { get; init; } -> int` — The index of the step about to be taken.
- `StepKind { get; init; } -> string` — The step's `TamingStep.Kind`.
- `Token { get; init; } -> TamingToken` — The caller's token.
- `WillTryFinalCommit { get; init; } -> bool` — True when this is the last step: after its cost the tame is tried, and `TamingCommittingEvent` is asked first.

## TamingAdvancingEvent `0.2.33` — A step is about to be paid and applied: cancel it to refuse (nothing is spent, the token stays valid).
- `Context { get; } -> TamingAdvanceContext` — What is asked.
- `Reason { get; set; } -> string` `1.0.0` — Why, for the player: when a handler cancels the event and sets this, the refused call answers `RefusedByMod:` and...

## TamingAttemptView `0.2.33` — One attempt in its owner's view.
- `Attempt { get; init; } -> TameAttemptId` — The attempt.
- `CompletedSteps { get; init; } -> int` — Steps done.
- `Definition { get; init; } -> string` — Its definition's id.
- `DisplayName { get; init; } -> string` — The name players see for the target creature, never null or empty (since 0.2.0-dev.32, `kiln:taming` v2): the...
- `DisplayNameSource { get; init; } -> DisplayNameSource` — Where `TamingAttemptView.DisplayName` comes from (the server's source of it; `DisplayNameSource.Derived` when the...
- `HeldRefunds { get; init; } -> int` — Refunds Kiln holds for this owner's return (`TamingDefinition.HoldRefunds`).
- `NextStep { get; init; } -> string` — The next step's kind (feed, weaken, tool, native); empty when every step is done.
- `Revision { get; init; } -> ulong` — The attempt's revision (the token's expected revision).
- `Spent { get; init; } -> IReadOnlyList<TamingCostView>` — The costs spent (at most 16 shown).
- `State { get; init; } -> TamingState` — Where it is.
- `StepChallenge { get; init; } -> Guid` — The server's challenge for the next request (the token's).
- `Target { get; init; } -> uint` — The target's server entity id: informational, never an entity to resolve on a client.
- `TimeLeft { get; init; } -> TimeSpan` — Simulation time until it expires (zero once it is over).
- `Token { get; } -> TamingToken` — The token a request made on this view names (`TamingRequest.New(view.Token)`), as `TamingProgress.Token` gives it: a...
- `TotalSteps { get; init; } -> int` — Steps in all.

## TamingBeginContext `0.2.33` — What `Taming.Begin` asks, as `TamingBeginningEvent` shows it to handlers.
- `TamingBeginContext(Guid RequestId, PlayerRef Player, EntityRef Target, string Definition, int TotalSteps)`
- `Definition { get; init; } -> string` — The definition's id.
- `Player { get; init; } -> PlayerRef` — The player who asks.
- `RequestId { get; init; } -> Guid` — The caller's request id.
- `Target { get; init; } -> EntityRef` — The creature to tame.
- `TotalSteps { get; init; } -> int` — How many steps the definition has.

## TamingBeginningEvent `0.2.33` — A taming is about to begin: cancel it to refuse (nothing is reserved yet).
- `Context { get; } -> TamingBeginContext` — What is asked.
- `Reason { get; set; } -> string` `1.0.0` — Why, for the player: when a handler cancels the event and sets this, the refused call answers `RefusedByMod:` and...

## TamingCanceledEvent `0.2.33` — The attempt was canceled by the player or a mod; its paid steps are as the refund policy says (`TamingProgress.Refunds`).

## TamingChangedEvent `0.2.33` — Base of the taming after-events: an attempt changed.
- `After { get; } -> TamingProgress` — The attempt now: after the change, with its state, steps, receipts and refunds.
- `Before { get; } -> TamingProgress?` — The attempt before the change (null for a start).
- `Cause { get; } -> string` — Why, in a word (a request, Expired, BodyGone, OwnerLeft, WorldEnded, DefinitionGone, UncertainCommit...).
- `Receipts { get; } -> IReadOnlyList<CostReceipt>` — The receipts of the cost of this change (at a final event, of every spent step).
- `RequestId { get; } -> Guid` — The request id that changed it (empty for a timeout, or a failure Kiln saw by itself).

## TamingChoicesResult `0.2.33` — The answer of `Taming.Choices`: the slots that can pay the attempt's next step, with the token of the view they were read on.
- `TamingChoicesResult(bool Ok, string? Reason, TamingToken? Token, IReadOnlyList<TamingItemChoice> Choices)`
- `Choices { get; init; } -> IReadOnlyList<TamingItemChoice>` — The slots that can pay the step, in the order the owner's inventories list them: the first 256...
- `Ok { get; init; } -> bool` — True when the list is the real one (it may be empty: weaken and native steps take no slot, and a feed or tool step...
- `Reason { get; init; } -> string?` — Why not, in words for a log: `AttemptClosed` (no such attempt of this player) or `WrongState` (the attempt is not...
- `Refusal { get; } -> TamingRefusal` — Why not, as a value: `TamingRefusal.None` when `TamingChoicesResult.Ok`, else the first word of...
- `Token { get; init; } -> TamingToken?` — The view the choices were read on: a request for one of them echoes it (`TamingRequest.New(choices.Token)`); null...
- `Truncated { get; init; } -> bool` — More slots could pay the step than the 256 `TamingChoicesResult.Choices` lists: these are the first 256 in the...

## TamingClient `0.2.33` — This game's view of its own taming attempts, as the server sends it on the channel kiln:taming (each owner gets their own attempts only): their state, step, revision...
- `const Capability = "taming.progress.client" -> string` — The capability: this game reads its own taming view.
- `const ServerCapability = "taming.progress.server" -> string` — The server's capability: `"taming.progress.server"`, on where a server world runs with Kiln.Network and sends each...
- `static Snapshot { get; } -> TamingOwnerView?` — The latest view, or null (none yet, disconnected).
- `static State { get; } -> TamingViewState` — Whether `TamingClient.Snapshot` is current, stale or there is none.

## TamingCommitContext `0.2.33` — What the final tame asks, as `TamingCommittingEvent` shows it to handlers: before the last step's cost, or on a cost-free retry.
- `TamingCommitContext(TameAttemptId Attempt, Guid RequestId, PlayerRef Owner, EntityRef Target, string Definition, IReadOnlyList<CostReceipt> EarlierCosts, ItemSelection? PendingSelection, int PendingQuantity, int PendingWear, bool CostFreeRetry)`
- `Attempt { get; init; } -> TameAttemptId` — The attempt.
- `CostFreeRetry { get; init; } -> bool` — True when this is `Taming.Retry` of a deferred tame: nothing is taken.
- `Definition { get; init; } -> string` — The definition's id.
- `EarlierCosts { get; init; } -> IReadOnlyList<CostReceipt>` — The receipts of the steps already paid.
- `Owner { get; init; } -> PlayerRef` — The player taming.
- `PendingQuantity { get; init; } -> int` — The items the last step would take; 0 when none.
- `PendingSelection { get; init; } -> ItemSelection?` — The slot the last step would be paid from; null on a retry or when it takes no slot.
- `PendingWear { get; init; } -> int` — The durability the last step would take; 0 when none.
- `RequestId { get; init; } -> Guid` — The caller's request id.
- `Target { get; init; } -> EntityRef` — The creature about to be tamed.

## TamingCommitDeferredEvent `0.2.33` — Every step is paid, but the tame was refused for now (a bind that may change, such as a full roster): the attempt is `TamingState.AwaitingCommit` and waits for a...

## TamingCommittingEvent `0.2.33` — The tame is about to be made (before the last step's cost, or a cost-free retry): cancel it to refuse; earlier paid steps stay paid by the definition's refund policy.
- `Context { get; } -> TamingCommitContext` — What is asked.
- `Reason { get; set; } -> string` `1.0.0` — Why, for the player: when a handler cancels the event and sets this, the refused call answers `RefusedByMod:` and...

## TamingCompletedEvent `0.2.33` — The attempt is over with a tame (after `TamedEvent`).

## TamingCostView `0.2.33` — A cost an attempt spent, as its owner's view summarizes it.
- `TamingCostView(ItemId Item, int Taken, CostState State)`
- `DisplayName { get; } -> string` — The name players see for `TamingCostView.Item`, as `ItemInfo.DisplayName` gives it on this side (a game client: the...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `TamingCostView.DisplayName` comes from (`DisplayNameSource.Derived` for no item).
- `Item { get; init; } -> ItemId` — The item.
- `State { get; init; } -> CostState` — Committed or uncertain.
- `Taken { get; init; } -> int` — Items taken, or durability units for a tool.

## TamingDefinition `0.2.33` — A taming, as a mod declares it: which creatures it tames, the steps a player takes in order (the last one tames), the timeouts, what happens to paid steps when the...
- `Creatures { get; init; } -> IReadOnlyList<string>` — Which creatures it tames: creatures registry ids (`game:enemy_wildbeast_wolf_earlygame`, a mod's `my-mod:wolf`); a...
- `HoldRefunds { get; init; } -> TimeSpan` — With a policy that gives paid steps back (`TamingRefundPolicy.RefundOnFail`, `TamingRefundPolicy.Escrow`): how long...
- `Id { get; init; } -> string` — The definition's id: `<mod id>:<name>` (`my-mod:wolf`), lower case, at most 128 characters, with the mod's own id as...
- `InactivityTimeout { get; init; } -> TimeSpan` — How long in simulation time without an applied step before the attempt expires: 1 to 300 s.
- `MaxAttemptDuration { get; init; } -> TimeSpan` — The longest an attempt lasts in simulation time: at least `TamingDefinition.InactivityTimeout`, at most 3600 s.
- `Pet { get; init; } -> string?` — The Kiln.Pets definition (`PetDefinition.Id`) a tame binds: when the tame commits, the owner's character gets a new...
- `RangeMeters { get; init; } -> double` — How close the player must be to the target for every step, in metres: 1 to 8.
- `Refund { get; init; } -> TamingRefundPolicy` — What happens to paid steps when the attempt ends without a tame.
- `RemoveTarget { get; init; } -> bool` — With `TamingDefinition.Pet`: the tamed wild body is removed once the pet record is made (the pet's own body comes...
- `RequireThresholdUntilCommit { get; init; } -> bool` — True (the default): the latest `WeakenStep` threshold holds for every later step and for the final tame, so a target...
- `Steps { get; init; } -> IReadOnlyList<TamingStep>` — The steps, in the order a player takes them: 1 to 64.
- `SummonPet { get; init; } -> bool` — With `TamingDefinition.Pet`: the new pet is summoned at once (a body next to its owner, as `Pets.Summon`); a summon...

## TamingDefinitionResult `0.2.33` — The answer of `Taming.Define`, as `PetDefinitionResult` is of `Pets.Define`.
- `TamingDefinitionResult(bool Ok, string? Reason, TamingDefinition? Definition)`
- `Definition { get; init; } -> TamingDefinition?` — The registered definition (the one that stays, when refused).
- `Ok { get; init; } -> bool` — True when the definition is registered (or the same one was already).
- `Reason { get; init; } -> string?` — Why not, in words for a log: its first word is `TamingDefinitionResult.Refusal` (`DefinitionInUse`).
- `Refusal { get; } -> TamingRefusal` — Why not, as a value: `TamingRefusal.None` when `TamingDefinitionResult.Ok`.

## TamingExpiredEvent `0.2.33` — The attempt ran out of time: `TamingDefinition.InactivityTimeout` without a step, or `TamingDefinition.MaxAttemptDuration` in all (the cause says which...

## TamingFailedEvent `0.2.33` — The attempt failed for a reason that is not a request: the target is gone, the owner left, the world ended, the definition went, the final tame was refused for good...

## TamingItemChoice `0.2.33` — A slot the server offers to pay a step: an inventory slot it read, as an `ItemSelection`, with a label for a menu.
- `TamingItemChoice(ItemSelection Selection, string Label)`
- `DisplayName { get; } -> string` — The name players see for the slot's item, as `ItemInfo.DisplayName` gives it (the game's text, Kiln's shipped name...
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `TamingItemChoice.DisplayName` comes from (`DisplayNameSource.Derived` for no item).
- `Label { get; init; } -> string` — A short text for a menu, made by the server: the item's `TamingItemChoice.DisplayName` and the count ("Cat Food Bait...
- `Selection { get; init; } -> ItemSelection` — The slot, as read: its inventory owner, slot, item and count.

## TamingOwnerView `0.2.33` — An owner's whole view of their taming attempts, as one snapshot.
- `TamingOwnerView(ulong WorldEpoch, ulong CharacterSession, ulong Sequence, IReadOnlyList<TamingAttemptView> Attempts)`
- `Attempts { get; init; } -> IReadOnlyList<TamingAttemptView>` — The attempts that run, and those that ended in the last few seconds (at most 16).
- `CharacterSession { get; init; } -> ulong` — The owner's join (a fresh random token each time).
- `Sequence { get; init; } -> ulong` — Strictly increasing within the session.
- `WorldEpoch { get; init; } -> ulong` — The server world session.

## TamingOwnerViewChangedEvent `0.2.33` — This game got a new view of its own taming attempts.
- `View { get; } -> TamingOwnerView` — The new view.

## TamingProgress `0.2.33` — An attempt as it is now: an immutable copy, never updated.
- `TamingProgress(TameAttemptId Id, PlayerRef Owner, ulong WorldEpoch, ulong CharacterSession, EntityRef Target, string Definition, TamingState State, int CompletedSteps, int TotalSteps, ulong Revision, Guid StepChallenge, TimeSpan StartedAt, TimeSpan LastProgressAt, TimeSpan ExpiresAt, IReadOnlyList<CostReceipt> Spent)`
- `CancelRequested { get; init; } -> bool` — A cancel was asked while a cost was being paid: it ends when the cost settled.
- `CharacterSession { get; init; } -> ulong` — The owner's join the attempt belongs to.
- `CompletedSteps { get; init; } -> int` — Steps applied so far; also the index of the next step.
- `Definition { get; init; } -> string` — The taming definition's id (`TamingDefinition.Id`).
- `ExpiresAt { get; init; } -> TimeSpan` — When the attempt expires if nothing changes: the earlier of the last progress plus...
- `Id { get; init; } -> TameAttemptId` — The attempt's id.
- `LastProgressAt { get; init; } -> TimeSpan` — When a step last applied (the start, before the first one).
- `Owner { get; init; } -> PlayerRef` — The player who began it.
- `Refunds { get; init; } -> IReadOnlyList<TamingRefund>` — The refunds made at the end (empty while it runs, and for a non-refundable definition).
- `Revision { get; init; } -> ulong` — Starts at 1 and goes up by one each time a step applies; part of the next `TamingProgress.Token`.
- `Spent { get; init; } -> IReadOnlyList<CostReceipt>` — The receipts of the steps paid so far.
- `StartedAt { get; init; } -> TimeSpan` — When the attempt began.
- `State { get; init; } -> TamingState` — Where the attempt is.
- `StepChallenge { get; init; } -> Guid` — The server's challenge for the current step; part of the next `TamingProgress.Token`.
- `Target { get; init; } -> EntityRef` — The creature being tamed.
- `Token { get; } -> TamingToken` — The token the next request echoes (`TamingRequest.New`): the challenge, the revision and the steps completed.
- `TotalSteps { get; init; } -> int` — The definition's number of steps.
- `WorldEpoch { get; init; } -> ulong` — The server world session the attempt belongs to.

## TamingRefund `0.2.33` — A refund of a paid step (the definition's `TamingRefundPolicy`), pairing the step's receipt with the receipt of what was given back.
- `TamingRefund(CostReceipt Paid, CostReceipt? Refund)`
- `Held { get; init; } -> bool` — Kiln holds this refund for the owner's return (`TamingDefinition.HoldRefunds`): the owner was not in game when the...
- `Paid { get; init; } -> CostReceipt` — The receipt of the step's cost, as it was taken.
- `Refund { get; init; } -> CostReceipt?` — The refund's receipt (`ItemCosts.Refund`); null when nothing was given back: the step was not refundable, or nothing...

## TamingRefundPolicy `0.2.33` — What happens to the costs of an attempt that does not end in a tame: the mod's choice, set per definition (`TamingDefinition.Refund`).
enum: NonRefundable, RefundOnFail, Escrow

## TamingRefundsForfeitedEvent `0.2.33` — Refunds Kiln held for an owner who was not in game were not given: the hold ran out (`TamingRefundsForfeitedEvent.Expired`) or the server world ended...
- `Attempt { get; } -> TameAttemptId` — The attempt the refunds are of.
- `Cause { get; } -> string` — `TamingRefundsForfeitedEvent.Expired` or `TamingRefundsForfeitedEvent.WorldEnded`: compare with those, never other text.
- `Definition { get; } -> string` — The definition.
- `const Expired = "Expired" -> string` — `TamingRefundsForfeitedEvent.Cause`: the hold ran out.
- `Owner { get; } -> PlayerRef` — The owner.
- `Paid { get; } -> IReadOnlyList<CostReceipt>` — The paid steps that were not given back.
- `const WorldEnded = "WorldEnded" -> string` — `TamingRefundsForfeitedEvent.Cause`: the server world ended (a restart, another world).

## TamingRefundsReturnedEvent `0.2.33` — Refunds Kiln held for an owner who was not in game when their attempt ended (`TamingDefinition.HoldRefunds`) went to the same character, in game again in this world.
- `Attempt { get; } -> TameAttemptId` — The attempt the refunds are of.
- `Definition { get; } -> string` — The definition.
- `Owner { get; } -> PlayerRef` — The owner, with the entity the refunds went to.
- `Refunds { get; } -> IReadOnlyList<TamingRefund>` — Each held refund and its receipt (one that the game refused for good, such as a tool that is another item in the new...

## TamingRefusal `0.2.33` — Why a `Taming` call (`TamingResult.Refusal`, `TamingChoicesResult.Refusal`) or a `NativeTaming.PetStep` (`NativeStepResult.Refusal`) was refused: the first word of...
enum: None, Other, NotOwner, OwnerOffline, OwnerLeft, NoCharacter, StaleSession, Busy, StaleStep, RequestConflict, RateLimited, StaleSelection, OutOfRange, Threshold, BodyGone, TemplateMismatch, Capacity, DefinitionUnknown, DefinitionInUse, DefinitionGone, WrongState, NativePending, CommitDeferred, AttemptClosed, Expired, Canceled, RefusedByMod, Refused, UncertainCommit, PartialCostCommitted, WorldEnded, NotWild, NotTameable, Tamed, Complete, NotEating, OtherPetSequence, SequenceRefused

## TamingRequest `0.2.33` — A taming request, in the one request shape of Kiln.Pets and Kiln.Taming (as `PetRequest`): its id and what it expects of the view it was made on.
- `TamingRequest(Guid RequestId, TamingToken? Token = null)`
- `static New(TamingToken? token = null) -> TamingRequest` — A new request with a fresh request id, made on `token`'s view.
- `RequestId { get; init; } -> Guid` — New for every intended action, the same for a network retry of it; not empty.
- `Token { get; init; } -> TamingToken?` — The attempt's token from the last answer: `Taming.Advance` and `Taming.Retry` need it; `Taming.Cancel` takes it when...

## TamingResult `0.2.33` — The answer of `Taming.Begin`, `Taming.Advance`, `Taming.Retry` and `Taming.Cancel`.
- `TamingResult(bool Ok, string? Reason, TamingProgress? Progress, PetSnapshot? Pet, Guid RequestId, bool StepApplied, IReadOnlyList<CostReceipt> Receipts)`
- `Ok { get; init; } -> bool` — True: the action did what it asked.
- `Pet { get; init; } -> PetSnapshot?` — The pet the tame made (a definition with `TamingDefinition.Pet`), as it was made; null otherwise.
- `Progress { get; init; } -> TamingProgress?` — The attempt after the call; null only when no such attempt exists.
- `Reason { get; init; } -> string?` — Why not, in words for a log, its first word `TamingResult.Refusal`: `NotOwner`, `OwnerOffline`, `StaleSession`...
- `Receipts { get; init; } -> IReadOnlyList<CostReceipt>` — The receipts of this call's cost (and of every spent step at a final result).
- `Refusal { get; } -> TamingRefusal` — Why not, as a value: `TamingRefusal.None` when `TamingResult.Ok`, else the first word of `TamingResult.Reason`...
- `RequestId { get; init; } -> Guid` — The request id the call ran under (the request's).
- `StepApplied { get; init; } -> bool` — True when a step applied, so its cost, if any, is spent.

## TamingStartedEvent `0.2.33` — An attempt started (`Taming.Begin` answered Ok).

## TamingState `0.2.33` — Where an attempt is (`TamingProgress.State`).
enum: Active, CostPending, AwaitingCommit, Committed, Canceled, Failed, Expired

## TamingStep `0.2.33` — One step of a taming: the base of `FeedStep`, `WeakenStep`, `UseToolStep` and `NativeStep` (no other step kind can be made).
- `TamingStep(TamingStep original)`
- `abstract Kind { get; } -> string` — The step's kind in words: `"feed"`, `"weaken"`, `"tool"` or `"native"`.

## TamingStepChangedEvent `0.2.33` — A step applied and its cost is spent.

## TamingToken `0.2.33` — The view of an attempt a request was made on (19e 4.2): the server's challenge (random, rotated by every applied step), the revision and the step index the server...
- `TamingToken(Guid StepChallenge, ulong ExpectedRevision, int StepIndex)`
- `ExpectedRevision { get; init; } -> ulong` — The attempt's revision the caller saw (`TamingProgress.Revision`).
- `StepChallenge { get; init; } -> Guid` — The server's random challenge for the current step (`TamingProgress.StepChallenge`); it changes every time a step...
- `StepIndex { get; init; } -> int` — The number of steps the caller saw done (`TamingProgress.CompletedSteps`): the index of the step it asks to take.

## TamingViewState `0.2.33` — Whether this game's view of its own taming attempts is current.
enum: Disconnected, Current, Stale

## TamingViewStateChangedEvent `0.2.33` — This game's taming view went current, stale or away.
- `State { get; } -> TamingViewState` — The state now.

## UseToolStep `0.2.33` — Use a tool: `Wear` durability off the exact gear item the player selected, through the game's own durability debit (`ItemCosts.Wear`).
- `UseToolStep(ItemId Item, int Wear = 1, bool AllowBreak = false)`
- `AllowBreak { get; init; } -> bool` — True: the wear may break the tool.
- `Item { get; init; } -> ItemId` — The tool's item (a gear item: the selection must hold one).
- `override Kind { get; } -> string`
- `Wear { get; init; } -> int` — Durability to take, 0 to 32767 (0: a use that costs nothing).

## WeakenStep `0.2.33` — Weaken: the target's health must be at most `MaxHealthFraction` of its maximum (no cost, no hidden damage).
- `WeakenStep(double MaxHealthFraction)`
- `override Kind { get; } -> string`
- `MaxHealthFraction { get; init; } -> double` — The most health the target may have, as a share of its maximum: above 0, at most 1 (0.4 = at 40 % health or less).
