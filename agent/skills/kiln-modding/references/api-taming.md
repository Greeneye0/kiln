# The mod API: taming (Kiln.Taming, dev.32+)

Part of the mod API guides ([api.md](api.md) is the index). Here: declaring a taming, driving an attempt, what Kiln settles
for you (exact costs, receipts, refunds, timeouts), binding a tame to a pet, and the game's own wildlife taming. The pet a tame
makes is [api-pets.md](api-pets.md); the exact-cost adapter under it is
[api-items.md](api-items.md#exact-costs-and-receipts-dev32). Grep [api-index/Taming.md](api-index/Taming.md) (and
`Blocks-pets.md` for `TamingBlock`) before you write a signature.

**Kiln provides the framework for taming mods; your mod decides what taming is.** Players see nothing new until they run a
mod that uses it. Kiln runs the attempts server-side: it claims the target,
takes each cost exactly from the slot the player picked, receipts it, replays a retried request instead of paying twice, times
the attempt out in simulation time, settles refunds and grants the pet record. You choose the creatures, the steps and their
costs, the refund policy, the times and the pet.

- Assembly: `Taming` (and `Pets`, `Items`, `Blocks` as you use them). Server side; a joined client has no attempts.
- Pages: `docs/kiln/modding/taming.md`, `docs/kiln/services/taming.md`, wiki https://frostdev.io/kiln/wiki/taming. Sample:
  `TamingSample` (`/tame begin|step|feed|retry|cancel|status`).
- Status: dev.32+. Ran on dedicated lab servers with bots (the natural bait, eat and pet flow with who made each step included), not
  with a client: a client's own petting, the client's progress display and a held refund over a real leave were not seen in a real game.

## Declare a taming

Three ways, one definition. The id is `<mod id>:<name>`, lower case; `Taming.Begin` takes it.

```csharp
// 1. data: a TamingBlock (blocks/*.json section "tamings"), items and pets named as blocks name them
var bait = Blocks.Define("wolf-bait", new ItemBlock { Name = "Wolf Bait", Stack = 20 });
var pet = Blocks.Define("tame-wolf", new PetBlock { Creature = "game:enemy_wildbeast_wolf_earlygame", Name = "Tamed Wolf" });
Blocks.Define("wolf", new TamingBlock
{
    Creatures = ["game:enemy_wildbeast_wolf_earlygame"],
    Steps = [TamingStepBlock.Weaken(0.4), TamingStepBlock.Feed(bait, 2)],
    Pet = (BlockHandle<PetBlock>)pet,
    Refund = TamingRefundPolicy.RefundOnFail,
});

// 2. code: a TamingDefinition (game item ids resolve once Items.Available); Kiln keeps its own copy
var defined = Taming.Define(new TamingDefinition
{
    Id = "my-mod:dog", Creatures = ["game:animal_wildlife_dog_*"],
    Steps = [new NativeStep(1), new NativeStep(1)],
    InactivityTimeout = TimeSpan.FromMinutes(2), MaxAttemptDuration = TimeSpan.FromMinutes(10),
});
if (!defined.Ok) Log.Warn($"taming not defined: {defined.Reason}");   // DefinitionInUse: attempts of the old one run

// 3. JSON text: Taming.DefineJson(json) takes one object or an array
Taming.DefineJson("""
  { "id": "my-mod:wolf2", "creatures": ["game:enemy_wildbeast_wolf_earlygame"], "pet": "my-mod:tame-wolf",
    "steps": [ { "kind": "weaken", "maxHealthFraction": 0.4 },
               { "kind": "feed", "item": "game:food_t1_raw_bad_meat_leanmeat", "count": 2 } ],
    "refund": "refundOnFail" }
  """);
```

| Member | Default and range |
|---|---|
| `Creatures` | game creatures by creatures-registry id (a trailing `*` takes a prefix: `game:animal_wildlife_dog_*`) or a creature block; others are refused `TemplateMismatch` before any cost |
| `Steps` (1 to 64, in order, the last one tames) | `FeedStep(ItemId, count 1..999)` a plain stack item; `WeakenStep(maxHealthFraction in (0, 1])`: no cost, the target's health must be at most that; `UseToolStep(ItemId, wear 0..32767, allowBreak)` a gear item; `NativeStep(1..255)` the game's own count (below). JSON kinds: `feed`, `weaken`, `tool`, `native` |
| `RangeMeters` | 3 (1 to 8): how close the player must be |
| `InactivityTimeout`, `MaxAttemptDuration` | 30 s (1 to 300 s), 300 s (inactivity to 3600 s); simulation time. TimeSpans in C#, numbers of seconds in JSON (`inactivitySeconds`, `maxAttemptSeconds`) |
| `Refund` | `NonRefundable` (default: paid steps stay paid). `RefundOnFail`: a failure that is not the player's (the body gone, the world ended, the owner left) gives paid steps back; a cancel or a timeout does not. `Escrow`: as `RefundOnFail`, and a cancel or a timeout gives them back too |
| `RequireThresholdUntilCommit` | true: the latest weaken threshold must hold at the tame |
| `Pet` | the id of a pet definition ([api-pets.md](api-pets.md)); null: no record |
| `RemoveTarget`, `SummonPet` | true, true: with a pet, the wild body goes once the record exists and the pet comes out |

A JSON item id is `game:<debug name lower case>` (`game:<name>~<8 hex>` when two share a name, `game:item_<8 hex>`, or
`0x<hex>`); an unknown field, a wrong type or an unknown item is an `ArgumentException` naming the path (`$.steps[1].count`) and
nothing registers. A mod's own items are named by a `TamingBlock` (or by `ItemId` in C#). **A definition needs no world**
(declare it in `OnLoad`), but game item ids resolve only once the game's items are readable: define from a tick where
`Items.Available` is true, as `TamingSample` does, or use a `TamingBlock` (Kiln waits up to about 2 minutes for the catalog;
if it is still unknown the taming is not defined and `Begin` answers `DefinitionUnknown`).

## Drive an attempt

Every action carries a **`TamingRequest`**: **your request id** and **the token of the last answer** (`TamingRequest.New(progress.Token)`;
the same request shape as Kiln.Pets' `PetRequest`). A new request for each intended action; the same request when you resend
after a hiccup (it can never pay twice). Capturing the target again for the resend is fine: since 1.0 a ref without a
serial (kiln.world had no answer then) and one with the creature's incarnation are the same target there.

```csharp
if (!Capabilities.Is(Taming.Capability)) return;                         // "taming.steps": a server world runs
var r = await Taming.Begin(player, EntityRef.Of(wolf), "my-mod:wolf", TamingRequest.New());   // a begin takes no token
if (!r.Ok || r.Progress is not { } p) { Log.Info(r.Reason ?? "refused"); return; }     // Busy, TemplateMismatch, OutOfRange, DefinitionUnknown, ...
r = await Taming.Advance(player, p.Id, TamingRequest.New(p.Token));      // weaken: no selection; p.Token is the last answer's
if (!r.Ok || r.Progress is not { } q) { Log.Info(r.Reason ?? "refused"); return; }
var choices = Taming.Choices(player, q.Id);                               // slots the server read, and the view's token
r = await Taming.Advance(player, q.Id, TamingRequest.New(choices.Token), choices.Choices[0].Selection);
if (r.Ok && r.Pet is { } tamed) Log.Info($"tamed: {tamed.Id}");            // the new Kiln.Pets record
else if (r.Refusal == TamingRefusal.CommitDeferred) { /* every step paid: Taming.Retry later; nothing more is taken */ }
```

- **`Begin`, `Advance`, `Retry` and `Cancel` all return `Task<TamingResult>`** (a begin's is complete at once: it takes no
  cost). Server tick thread; `await` them.
  `Begin` claims the target (another attempt is `Busy`) and holds a roster slot for the pet.
- **Feed and tool steps take a selection**: one slot, read by the server (`Taming.Choices`, or `ItemSelection.Of` of an
  `Items.Read` slot). Nothing searches when the cost runs; a slot that changed is `StaleSelection` and **nothing** is taken.
  A client never names a slot id: build a picker from `Choices` and send back which row. Show each row's `DisplayName`
  (the item's name for players) or `Label` ("Cat Food Bait x4"), never the slot id.
- **Weaken and native steps take none.**
- **The token rotates.** Keep the last `TamingResult.Progress`; the next request is `TamingRequest.New(progress.Token)` (its
  `StepChallenge`, `Revision`, `CompletedSteps`). A stale one is `StaleStep` / `StaleSession`, with nothing taken.
  `Taming.Cancel` works by attempt id: `TamingRequest.New()` (no token) cancels from a stale view; with a token it cancels only
  while that token is current. `Taming.Inspect(id)` reads the attempt; it is gone 10 simulation minutes after it closed.
- **`Choices` lists the first 256 slots** and sets `Truncated` when more could pay (never a refusal for many slots).
- **Decide by `r.Refusal`** (`TamingRefusal`, the same words as `PetRefusal` for the same meanings; `Reason` is text for
  logs): `Busy`, `NotOwner`, `OwnerOffline`, `StaleSession`, `StaleStep`, `RequestConflict`, `StaleSelection`, `OutOfRange`,
  `TemplateMismatch`, `DefinitionUnknown`, `Capacity`, `RefusedByMod`, `CommitDeferred`, ... (`Other` for a word a later Kiln
  adds).
- **Rows:** `kiln.taming` for `Taming.Define` and `DefineJson` (a definition is data: made when your mod loads, before any
  world runs); `taming.steps` for the attempts (on while a server world runs), and an attempt also needs the rows of its
  definition's steps: `items.costs.exact` (feed, and any refund), `items.costs.wear` (tool), `taming.native` (native),
  `pets.records` (names a pet). `Taming.Begin` throws `KilnUnavailableException` naming the one that is off, `Advance` for
  its step's.
- **A tame that cannot bind yet** (a full roster, a transient refusal) leaves the attempt `AwaitingCommit` with
  `CommitDeferred`: every step is paid, `Taming.Retry` takes nothing more and tries again.

## Your choices, Kiln's mechanism

| You decide | Kiln does |
|---|---|
| the steps and their costs | takes each cost exactly from the selected slot, once per request id, and receipts it |
| `Refund` | settles the policy at the end, refunds each receipt once, never an uncertain one |
| the times and range | runs them in simulation time, settles a cost in flight before it ends an attempt |
| `Creatures` | refuses others before any cost |
| `Pet`, `RemoveTarget`, `SummonPet` | holds the roster slot from Begin, refuses a full roster before the last cost, grants the record, then removes the wild body and summons the pet |
| cancel in `TamingBeginningEvent`, `TamingAdvancingEvent`, `TamingCommittingEvent` | spends nothing for a canceled step; the token stays valid |

Events (server tick thread): `TamingStartedEvent`, `TamingStepChangedEvent`, `TamedEvent` (the one ownership event: `Pet`),
`TamingCompletedEvent`, `TamingCommitDeferredEvent`, `TamingFailedEvent` / `TamingCanceledEvent` / `TamingExpiredEvent` (each
with `After.Refunds`). All have `After`, `Before`, `Cause` (a word: Expired, BodyGone, OwnerLeft, WorldEnded, ...) and `Receipts`.
A refund goes back to the same owner in the same world. For a player who has left, it is held only when the definition says so
(`HoldRefunds`, a TimeSpan, JSON `holdRefundsSeconds`, default none): the same character back in this world before the hold
ends gets it (`TamingRefundsReturnedEvent`), else it is forfeited (`TamingRefundsForfeitedEvent`, `Cause` `Expired` or
`WorldEnded`). Holds are saved with the world: one forfeited `WorldEnded` comes back when that world runs again (a restart,
or a host back in it), so the same attempt can still end with `TamingRefundsReturnedEvent`. Each owner's game can show its own
attempts: `TamingClient.Snapshot` (`TamingOwnerView`, channel `kiln:taming`, `TamingClient.Capability`); a request made on
a view names `TamingRequest.New(view.Token)`.

## The game's own taming

A wild dog, cat, goat, bunny, catdeer, turkey, yak, capybara or sanddigger tames the game's way: its favourite bait is placed
near it and it eats it; a player pets it while it eats (one step, about 3.75 s); at its required steps it becomes a farm animal.
Kiln changes none of that.

- `NativeTaming.Read(entity)` says where an animal is (`NativeTamingState`: `Phase`, `Progress`, `Required`, `Bait`,
  `BaitTemplate` (the favourite bait's template Guid), `EatDuration`); `NativeTamedEvent`, `NativeTamingProgressEvent`, `NativeBaitEatenEvent`
  report it. Ask `NativeTaming.Available` (`taming.native`). `NativeBaitEatenEvent` (a hook's `BaitEaten`) comes only for a meal
  the game finished (eaten to the end, or a step took it): a bait picked up or removed mid-meal gives none (the pickup is an
  `ItemsReceivedEvent` with the bait as `Source`), except on a build where Kiln cannot read the game's mark (then as in 33.22).
- A `NativeStep` in a definition follows the game's count, so a taming can be the game's, Kiln's, or both. The game keeps no owner,
  but Kiln names who made each step it watched (`taming.native_observe`, on where the sigdb feature `taming.native_flow`
  resolves): `NativeTamingProgressEvent.By`, `NativeTamedEvent.TamedBy` and `StepsBy`, `NativeTamingState.TamedBy` and
  `LastStepBy`; null (or empty) when Kiln did not see the step, and then your mod decides who gets credit.
- Since 1.0 the watch tells animals apart by their entity serial (`world.entity_incarnation`), not the id alone: an animal
  that takes a gone animal's id is new (no event from the old one's state; `TamedBy`, `LastStepBy` and `StepsBy` start
  empty; a farm animal first seen tamed gets no `NativeTamedEvent`, so a hook's `Tamed` never removes it). The same
  animal keeps `TamedBy` while nobody listens. Without a readable serial it goes by id, as before. `TamedBy` is the
  session's memory, never saved, and an animal whose area the server unloads and loads again comes back as a new one.
- `NativeTaming.PetStep(creature, player)` makes one step of the game's taming for a player in game (lab-proven on the
  server; a player who is not there is `OwnerOffline`); `PetStep(creature)` with nobody named stays experimental (KILNX002).
  `NativeTaming.Hook(creature, new NativeTamingHook { Progress, BaitEaten, Tamed })` hooks the game's taming of your
  creatures; `Tamed` answers `NativeTamedOutcome.Keep` (the farm animal stays) or `Remove` (you made your own result). `NativeTaming.PlaceBait(creature, at, distance)`
  (experimental, KILNX002) places the animal's favourite bait and answers it only when the animal chose it (else none). It
  takes no item. On wherever a server world runs (`taming.native_bait`: a dedicated server or a hosted world); it throws in
  the main menu and in a joined game. Lab-proven with a dog on a dedicated server; hosted worlds, other animals, several
  players and many baits are not tried live yet.
- The registry can edit it: `creatures.tamingSteps` (and `Tameable`, `FavoriteBait` read only) per creature
  ([api-registry.md](api-registry.md)).

## Farm-animal produce (AnimalProduce, 0.2.0-dev.32.37 / mod API 0.2.56)

Tamed animals refill their own inventory on a timer: by default every 600 s a goat adds Milk +1 (up to 8), a yak Raw Wool, a
turkey Eggs, a capybara Capybara Bristles (up to 10). Player-planted fruit trees refill the same way (`ProducerKinds.Other`).
The game's server program counts the time down, which stands still while the animal is Unhappy (`Paused`). Players collect
the produce with the game's own interaction. Server only, tick thread, capability `taming.produce` (`AnimalProduce.Available`).

- Read: `AnimalProduce.All(kinds = TamedAnimals)`, `AnimalProduce.Read(entity)` -> `ProduceState` (`Template`, `Cycle`,
  `TimeLeft`, `Due`, `Items` of `ProduceItem(Item, PerCycle, Max)` with `Stored` and `DisplayName`, `IsTamed`, `IsAnimal`,
  `ProducerKind`, `Paused`, `OwnCycle`, `Position`, `DisplayName`); `AnimalProduce.Template(guid)` ->
  `ProduceTemplate` (needs `kiln.gamedata`).
- Speed: no Kiln factor (API, not features). Build it: look at `AnimalProduce.All()` every few steps; a `TimeLeft` that went
  up since your last look is a new cycle: `SetTimeLeft(e, TimeLeft / factor)` once, and remember what you wrote
  (docs/kiln/services/taming.md "A speed of your own").
- Per animal: `SetTimeLeft(entity, left)` (written as given), `SetCycle(entity, cycle)` / `ResetCycle(entity)` (needs
  `kiln.creatures`; from the next cycle). What an animal produces is its template's, so change it with
  `SetTemplateItem(template, index, item, perCycle, max)`. Use `SetTemplateCycle(template, cycle)` and
  `ResetTemplate(template)` for a template's cycle.
- **No produce from an unhappy animal.** `ProduceState.Paused` is true while a tamed animal has an unmet need (a sheltered
  bed, sleep, food) or a wild one is run by the wildlife behaviour; nothing Kiln writes brings a refill then. The needs
  are `Animals` (Kiln.Creatures, [api-pets.md](api-pets.md) "The game's own tamed animals"): `Animals.Find(e).Needs`, and `Animals.Reset` / `AssignBed` repair an
  animal the game left hungry or bedless. `ProducerKind` is tamed/wild/other, not the species (`AnimalInfo.Kind`).
- A cycle of zero is refused (the game would never refill). Own cycles and template edits are your mod's and are removed
  when it unloads. Kiln saves none of it, and the game's save does not keep the time left: after a restart every producer
  starts a whole cycle. Set own cycles again once the world runs (entity ids are new); record `TimeLeft` yourself if a
  running cycle must survive.
- Per base: filter by `Bases.Of(animal.Entity)` (Kiln.Blocks), e.g. 2 % faster per survivor: the speed recipe with
  `factor = 1 + 0.02 * survivors`.
- Guide: docs/kiln/services/taming.md "Farm-animal produce"; research: docs/re/taming.md 10.

## Tests

`KilnHarness.Taming` (dev.32+, [testing.md](testing.md)) runs Kiln's real attempt engine on the kit's world: `kiln.Taming`'s
`Join` and `Place` make the player and the creature, `Give` items, `Hurt` it, then `Taming.Begin`, `Advance`, `Retry` and `Cancel` in
`kiln.Run`, with exact stack takes and refunds on the kit's inventories; tamings your `OnLoad` defined stay. It wears no tools
and runs none of the game's own taming (`NativeStep` counts the steps the test makes): check those, and the flow with a
player, on a local server with commands like `TamingSample`'s, reading `kiln.log` (`taming:` lines) and each `r.Refusal`.
