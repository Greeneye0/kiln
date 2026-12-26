<!-- SPDX-License-Identifier: MIT -->
# Kiln.Taming: the taming framework (since 0.2.0-dev.32)

Kiln provides the framework for taming mods: it makes taming possible and does not decide what taming is. Players see nothing new until they run a mod that uses it. Kiln.Taming ships the mechanism of dossier chapter 19e:
attempts, server challenges and a replay cache, exact-cost steps with receipts, timeouts, before- and after-events, and
the settlement of costs at the end. It also ships the game's own taming as mechanism (`NativeTaming`). **Every policy is
the mod's declaration** (`TamingDefinition`):
- what each step costs;
- whether paid steps come back when an attempt fails (non-refundable, refund on fail, escrow);
- the timeouts and the range;
- which creatures it tames;
- the pet a tame makes.

Kiln's sample is only a sample.

| | |
|---|---|
| Side | server (the authoritative world) |
| Threads | every `Taming.*`, `NativeTaming.*` and `AnimalProduce.*` call on the tick thread (`AnimalProduce.Available` any thread), but `Taming.Definition` and `Taming.Definitions` (any thread, as Kiln.Pets' `Pets.Definition`) |
| Capabilities | `kiln.taming` (definitions: a mod defines its tamings when it loads, before any world runs), `taming.steps` (Kiln's steps: the attempts, while a server world runs), `taming.native` (the game's taming read and driven: sigdb), `taming.native_flow` (sigdb: the natural flow and the layouts who-made-a-step reads), `taming.native_observe` (who made a native step: on where `taming.native` and `taming.native_flow` are), `taming.progress.server` / `taming.progress.client` (each owner's view of their attempts, channel `kiln:taming`), `taming.produce` (farm-animal produce, `AnimalProduce`: while a server world runs); an attempt of a definition also needs the rows of its steps: `items.costs.exact` (feed), `items.costs.wear` (tool), `taming.native` (native), `pets.records` (a definition that names a pet) |
| Costs | [item-costs.md](item-costs.md): `ItemCosts.Take` for feed steps, `ItemCosts.Wear` for tool steps, `ItemCosts.Refund` for refunds |
| Binds to | [pets.md](pets.md): a tame of a definition with `Pet` grants a Kiln.Pets record |
| Game research | [docs/re/taming.md](../../re/taming.md): the game's taming (wildlife, bait, petting, the farm transformation) and the farm animals' produce (section 10) |

## A taming, as a mod declares it

```csharp
var defined = Taming.Define(new TamingDefinition
{
    Id = "my-mod:wolf",
    Creatures = ["game:enemy_wildbeast_wolf_earlygame"],          // creatures registry ids; "game:animal_wildlife_dog_*" for a prefix
    Steps = [new WeakenStep(0.3), new FeedStep(meat, 2), new UseToolStep(whistle, Wear: 5)],
    Pet = "my-mod:wolf-pet",                             // a Kiln.Pets definition: a tame grants a record of it
    Refund = TamingRefundPolicy.Escrow,                  // the default is NonRefundable
});
if (!defined.Ok) Log.Warn($"{defined.Refusal}: {defined.Reason}");   // DefinitionInUse: attempts of the old one run
```

The steps run in order; the last one tames.

| Step | What it checks | What it costs |
|---|---|---|
| `FeedStep(item, count)` | the selection is the owner's plain stack of the item holding `count` | `count` items from that slot only (`ItemCosts.Take`) |
| `WeakenStep(maxHealthFraction)` | the target's health is at most the fraction of its maximum (no damage is dealt by the step) | nothing |
| `UseToolStep(item, wear, allowBreak)` | the selection is the owner's stamped gear item of that item | `wear` durability through the game's debit (`ItemCosts.Wear`; 0: a use that costs nothing) |
| `NativeStep(steps)` | the game's own progress of a tameable wild animal rose by `steps` since the previous applied step (a player petting it while it eats its bait, or `NativeTaming.PetStep`) | nothing of Kiln's (the bait is the game's) |

Fields and bounds:

| Field | Default | Bounds |
|---|---|---|
| `Steps` | - | 1 to 64. Feed 1 to 999 items; weaken in (0, 1]; tool wear 0 to 32767; native 1 to 255 |
| `Creatures` | - | at least one id |
| `RangeMeters` | 3 | 1 to 8 |
| `RequireThresholdUntilCommit` | true | the latest weaken threshold holds for every later step and the tame |
| `InactivityTimeout` (JSON `inactivitySeconds`) | 30 s | 1 to 300 s |
| `MaxAttemptDuration` (JSON `maxAttemptSeconds`) | 300 s | at least the inactivity, at most 3600 s |
| `Refund` | `NonRefundable` | `NonRefundable`, `RefundOnFail`, `Escrow` |
| `Pet` | null | a Kiln.Pets definition id |
| `RemoveTarget` | true | with a pet |
| `SummonPet` | true | with a pet |
| `HoldRefunds` (`TimeSpan`; JSON `holdRefundsSeconds`) | zero (no hold) | 0 to 24 hours (86400 s): with `RefundOnFail` or `Escrow`, how long Kiln holds a refund for an owner who left ([below](#costs-and-the-refund-policy)) |

The same in JSON: `Taming.DefineJson(json)`, one object or an array ([modding/taming.md](../modding/taming.md)); the
schema is `schema/kiln-taming.schema.json` (kiln lint and the editor check `tamings/*.json` with it).

## An attempt

| Call | What it does |
|---|---|
| `await Taming.Begin(player, target, definition, request)` | A task, as every action's answer (it takes no cost, so it is complete at once). Checks the definition, the owner, the target (its creature, alive, in range) and the claim. It posts `TamingBeginningEvent` (cancelable), claims the target (another attempt on it is `Busy`) and holds the pet's roster slot. It then posts `TamingStartedEvent` and answers with the first token. |
| `Taming.Advance(player, attempt, request, selection)` | Checks the token, range, target and threshold, and posts `TamingAdvancingEvent`. For the last step it also preflights the pet's slot and posts `TamingCommittingEvent`. It takes the exact cost and applies the step (`TamingStepChangedEvent`). After the last step it tames. |
| `Taming.Retry(player, attempt, request)` | The cost-free retry of a deferred tame (`AwaitingCommit`): it checks again and binds, taking nothing. |
| `Taming.Cancel(player, attempt, request)` | Ends the attempt, by its id: a request without a token cancels from a stale view; one with a token cancels only while it is current (`StaleStep`). Only its owner cancels it, an attempt id is never reused, and a cost in flight settles first. |
| `Taming.Inspect(attempt)` / `Taming.Choices(player, attempt)` | Reads only: the attempt now, and the owner's slots that can pay the next step (as server selections: the first 256, with `Truncated` when more could pay). Each `TamingItemChoice` has the item's `DisplayName` and `DisplayNameSource` and a menu `Label` that leads with it ("Cat Food Bait x4"; the server's text, English on a dedicated server). |

**Requests and tokens.** Every action takes a `TamingRequest(RequestId, Token)`, the one request shape of Kiln.Pets
(`PetRequest(RequestId, ExpectedStateRevision)`) and Kiln.Taming: `TamingRequest.New(progress.Token)`. Each answer's
`Progress.Token` (and `Choices(...).Token`) is the token for the next action: `StepChallenge` (random, rotated by every
applied step), `ExpectedRevision` and `StepIndex`. A client echoes it with its own request id (`Begin` takes none):
- **A new id for each intended action**, and **the same id for a network retry**: the same request again returns the
  same task or result and never a second cost.
- **The same id with another action** is `RequestConflict`. An entity the request names (the begin's target, the
  selection's owner and item) is compared by `EntityRef`'s same-entity rule (since 1.0): a resend that captured the
  target again while kiln.world had no answer for it (serial 0 against the creature's incarnation) is the same request;
  another serial of the entity (another incarnation, a spawn stamp against none) is another action.
- **An old token under a new id** is `StaleStep`, so a completed tool step can never be replayed against an identical
  next one.

**Refusals.** A refused call answers `Ok = false` with a reason for a log, and its first word as a value,
`TamingResult.Refusal` (`TamingRefusal`: `NotOwner`, `OwnerOffline`, `Busy`, `StaleStep`, `RequestConflict`,
`OutOfRange`, `Threshold`, `TemplateMismatch`, `Capacity`, `RefusedByMod`, `CommitDeferred`, `AttemptClosed`, ...;
`Other` for a word a later Kiln adds). Decide by it, never by the text: `if (r.Refusal == TamingRefusal.TemplateMismatch)
...`. The same meaning has the same word as Kiln.Pets' `PetRefusal` (`Busy`, `Capacity`, `NotOwner`, `OwnerOffline`,
`RequestConflict`, `RefusedByMod`, `UncertainCommit`, ...). A mod's veto of a before-event is `RefusedByMod` (the attempt
goes on); `Canceled` is only an attempt that ended canceled.

A handler can say why (since 1.0): set the event's `Reason` before `e.Cancel()`, and the refused call answers
`RefusedByMod: ` and those words. Kiln shows a taming refusal to nobody itself: the mod that asked shows it to its player.
Left unset, the answer names the mod that refused.

Limits (Kiln's policy, not the game's):
- 10 requests a second per player;
- 256 requests per attempt;
- 512 running attempts per world;
- closed attempts answer their replays for 10 minutes of simulation, then stay closed (`AttemptClosed`), never run again.

**States.**

| State | Meaning |
|---|---|
| `Active` | waiting for the next step |
| `CostPending` | a cost or the bind settles (another request is `Busy`) |
| `AwaitingCommit` | every step is paid; the tame waits for `Retry` |
| `Committed` | tamed |
| `Canceled` | canceled |
| `Failed` | a failure, in a word: `BodyGone`, `OwnerLeft`, `WorldEnded`, `DefinitionGone`, `UncertainCommit`, `PartialCostCommitted`, `Refused: ...` |
| `Expired` | the cause names what ran out: `InactivitySeconds` (`InactivityTimeout`), `MaxAttemptSeconds` (`MaxAttemptDuration`) |

**Timeouts** run on the game's own 60 Hz world clock (each step adds what the clock advanced in it, as Kiln.Pets' timers:
a dedicated server steps 15 to 25 times a second, so a step is not 1/60 s; a paused world's clock stands still).
- Only an applied step refreshes the inactivity timeout. Refusals, replays, `Inspect`, `Choices` and failed retries do not.
- The earlier deadline wins, in `AwaitingCommit` too.
- A timeout, cancel or failure that comes while a cost or the bind settles waits for it: the receipt decides what was
  spent, and a cost is never assumed away.

**Order of events.**
- Success: `TamingAdvancingEvent`, `TamingCommittingEvent`, then `TamingStepChangedEvent`, `TamedEvent`,
  `TamingCompletedEvent`. Kiln.Pets' `PetGrantedEvent` comes in the step the record is made, before `TamedEvent`.
- Deferred: `TamingStepChangedEvent`, then `TamingCommitDeferredEvent`.
- The end: `TamingCanceledEvent`, `TamingExpiredEvent` or `TamingFailedEvent`, after the refunds settled.

Before-events carry copied, read-only contexts. A canceled one spends nothing and answers `RefusedByMod`, and the same
token stays valid. While a
before-event runs, its attempt is guarded (19e 4.4): a handler that calls `Taming.Cancel` on it gets the cancel's answer
once the event is over, and the attempt then ends with nothing new spent (no step's cost, no bind); a handler's `Begin` on
the same target claims it first, and the `Begin` that posted the event answers `Busy`.

## Costs and the refund policy

A step's cost is exact and receipted ([item-costs.md](item-costs.md)): `Progress.Spent` lists every receipt.

| Policy | Cancel | Timeout | Failure (target gone, world ended, owner left, refused for good) | Tame |
|---|---|---|---|---|
| `NonRefundable` (default) | kept | kept | kept | kept |
| `RefundOnFail` | kept | kept | given back | kept |
| `Escrow` | given back | given back | given back | kept |

- **Refunds** go through `ItemCosts.Refund`, once per paid receipt, under a request id derived from the paid one: a
  second settlement can never refund twice. `Progress.Refunds` pairs each paid receipt with its refund's receipt. A refund
  the adapter refuses before it runs (its row went off) is a refused receipt there (`NotRun`, with the reason): the end
  still comes with its event and its answer.
- **A partial take** (the game took less of the stack than the step asked: disposition `Partial`) is never the step. It
  ends the attempt `PartialCostCommitted` with that receipt (spent as it says; the policy decides whether it comes back),
  and the rest is never taken again (19e 5.2). A gear wear another hook changed (`ModifiedByOtherMod`) is the use, once.
- **An uncertain receipt** (a fault inside the game's change) is never refunded or retried. It ends the attempt
  `UncertainCommit` with that receipt, and the policy still applies to the receipts that are certain.
- **A refund reaches only an owner in game, in the world the step was paid in.** By default an attempt that fails because
  its owner left (`OwnerLeft`), or ends with its world (`WorldEnded`), refunds nothing even with `Escrow` or
  `RefundOnFail`: the refund's receipt in `Progress.Refunds` says why (`StaleSession`, `WrongWorld`).
- **Held refunds, the mod's opt-in** (`HoldRefunds` above zero, owner decision 11-27: no refund for a player who left
  unless the mod opts in). When the owner is not in game as the attempt ends (they left, or left while the refund was on
  its way), Kiln submits nothing into the session that is gone and holds the refunds (`TamingRefund.Held`, in
  `Progress.Refunds` and the end event). Once the same character (the same character id, and the same Steam id whenever
  both are known, falling back to the character id when Kiln does not know the Steam id — never another character of the
  account or another Steam account) is in game again in the same server world, Kiln gives them into that session's
  inventories. Kiln records the character from the server at the start, even when a mod passes only an account. If the
  server could not identify the paying character, Kiln logs a warning and the refund stays held until expiry or world
  end. Kiln calls
  `ItemCosts.Refund(receipt, requestId, holder)` and posts `TamingRefundsReturnedEvent` with the receipts. The game
  picks a slot when the original one is unavailable in the new session. A full inventory (or a session that was gone after
  all) keeps the refund held and it is tried again, each try under a request id of its own (kiln.item_costs answers an id
  it settled from its record, so the same id would only bring the first refusal back), 2, 4, 8, ... seconds apart up to
  a minute; the end of the hold or of the world forfeits it (clearing `TamingRefund.Held` on the attempt, logging a
  warning on expiry, and posting `TamingRefundsForfeitedEvent`, its `Cause` one of the
  constants `TamingRefundsForfeitedEvent.Expired` and `.WorldEnded`). Held refunds live in a store, Kiln.Taming's own in
  the running server process (a restart forfeits them; dev.32 round 3's Gate save backs the store with the world's
  save). With the Gate's save, a world session reads its saved holds back for its first 120 seconds of world time (the
  Gate hands the list back at a turn after the world loads, which can come after Kiln.Taming has written the list in
  that session): what the save brings is kept and written again with the holds of that session. The Gate can apply the
  load and a Kiln.Taming write of the same step in one turn, the load first, and a write replaces the whole list; so
  kiln.pets keeps the list the load handed back for the rest of the session (Kiln-internal, not a Gate key), and
  Kiln.Taming takes the saved holds from that copy too, each once. Once a mod's saved list has come and its list holds
  that mod's holds, the mod's list is not read again in that session; the 120 seconds stay the bound for a mod whose
  save has no list. A known limit: if another mod also wrote a taming mod's list, the load hands its record back too and
  kiln.pets keeps only the list applied last; one applied after the mod's reads ended is not read (Kiln.Taming's next
  write puts the mod's holds back). A world's list carries only that world session's holds, and each world's rows start
  empty (kiln.pets), so a world never takes another world's holds. Within a session, an attempt held, given back or
  forfeited in it as that session's hold is never taken from a list again, and neither is an element of another taming mod's definition; a receipt given back (or whose refund
  is uncertain, or that kiln.item_costs answers `AlreadyRefunded`) is never held again while the server process runs. A
  hold forfeited only because its world ended (`WorldEnded`) stays in that world's save: when that world runs again (a
  restart, or a host who goes back to it, straight away or after another world), the hold comes back once with the time
  it had left, and its owner can still get it (`TamingRefundsReturnedEvent` of the same attempt). Across starts without
  its taming mod, a held refund stays set aside in the world's save (`owner_missing`) and comes back when the mod
  returns (since 1.0; 0.2.0-dev.33.28 and older drop it at a start without the mod). A list that lands after the 120 seconds is not read. A paid receipt is still given back at most once, whichever path or id asks (kiln.item_costs keeps its own
  record of every paid receipt, and a hold never has two tries running). A tool's durability is not given back
  in a later session: the tool is another item entity then (the receipt says `StaleSelection`). A known limit: a taming
  mod removed while it holds refunds keeps its last list (Kiln.Taming's later writes for it are refused), so if it is
  installed again after a restart, that list can bring back a hold given back since, and its owner could get it twice.
- **Not promised:** crash atomicity across the inventory and the pet record. A committed receipt means the inventory
  changed in the running world, nothing more.

## Taming progress on the owner channel

Each owner in game gets their own attempts, and nobody else's, on the channel `kiln:taming` (19e 5.4; the same shape
as Kiln.Pets' `kiln:pets`): a full, bounded binary snapshot at most 5 times a second while it changes, once a second as
a keepalive while attempts run, and one empty snapshot when the last one is gone. A fresh random session token per join
and a strictly increasing sequence within it; a game without Kiln, or without the channel, gets none built.

On the owner's game, `TamingClient.Snapshot` is the newest `TamingOwnerView` (one immutable snapshot: read it once per
frame), `TamingClient.State` says whether it is current or stale (no keepalive for 3 s while attempts run), and
`TamingOwnerViewChangedEvent` / `TamingViewStateChangedEvent` say when either changes. Each `TamingAttemptView` has the
attempt id, the definition, the state, the steps done and in all, the next step's kind, the revision and server challenge
(what a mod's own UI echoes back through its own request path), the time left (`TimeLeft`; a view saying more than an
attempt can last, 3600 s, is malformed and refused), the target's server entity id
(informational, never an entity to resolve on a client), the costs spent (at most 16, each `TamingCostView` with its
item's `DisplayName`, named on the owner's game in its language), the refunds held for the owner and, since 0.2.0-dev.32
final, the target's `DisplayName` and `DisplayNameSource` (the server's name of the creature when the attempt began:
Kiln's creature catalog, else one made from its template's debug name; never empty).
An attempt that ended stays 5 s in the view, so the end state reaches the UI.

**Versions.** v1 (the 0.2.0-dev.32 betas) has no target name. v2 (0.2.0-dev.32 final) is v1 with the target's name (at most
128 bytes of UTF-8) and its source at the end of each attempt's entry, and a first byte of 2. A v1 reader refuses a view whose
first byte is not 1, so a game that reads v2 says so in its hello (handshake property `kiln.taming.view` = `2`), and the
server writes v2 to such a game and v1 to every other, a beta 2 game included. The channel's version stays `1`, so the games
keep matching. A v2 game on a server that writes v1 reads it as before; its `TamingAttemptView.DisplayName` is then made from
the target's entity id ("Entity 000001f4") and its source is `Derived`. A view never changes gameplay: every
request is checked again on the server.

| Limit | |
|---|---|
| attempts per view | 16 (newest first) |
| costs per attempt | 16 |
| a view | 16 KiB |

## The tame and Kiln.Pets

A definition with `Pet` holds a slot of that pet definition from Begin. The slot counts against
`PetLimits.RetainedPerCharacter` and the roster's 128 records, with the other running tames. It is checked again before the
last step's cost: a full roster refuses (`Capacity`) before anything is taken.

At the commit, the owner's character gets a new record (`Pets.Grant`); that is the ownership commit, and it settles at the
roster's next step. Then, as the definition says, the tamed wild body is removed (`RemoveTarget`) and the pet is summoned
(`SummonPet`). Neither undoes the record. If the roster filled meanwhile, the answer is `CommitDeferred` and `Retry`
binds without a cost.

A definition with no pet binds nothing: the tame is the attempt's own result (`TamedEvent`) and the mod's handlers decide
what it means.

## The game's own taming (NativeTaming)

[docs/re/taming.md](../../re/taming.md) has the research.

A tameable wild animal eats a bait of its favourite template. Each **petting while it eats** is one step. At its required
steps the game makes it a farm animal (faction FarmAnimal, `IsTame`). Kiln hooks nothing in it and never erases a native
offer.

Since 0.2.0-dev.32.16, the native reader resolves `DynamicWildlife`, `Actor` and `InteractionOfferRuntime` field paths and sizes once through `kiln.types`, rather than compiling their offsets into the service. A missing wildlife field holds `taming.native` and its dependent observation (but for the mark of a finished meal: below, **A finished bait**); a missing actor or offer field holds only `taming.native_observe`. Kiln's own taming steps and the independent sigdb flow probe are unchanged. The feature's existing refusal is checked first, so its reason is not replaced by a layout error. `taming.native_bait` needs `taming.native`, so a layout error holds it too.

| Call or event | What it is |
|---|---|
| `NativeTaming.Read(creature)` | the animal's taming now: tameable, progress, required steps, phase (wild, pursuing, eating, tamed, dead), its bait and favourite bait template, sensor range, eat time |
| `NativeTaming.PlaceBait(creature, at, distance)` | **Experimental (KILNX002).** Places the animal's favourite bait at `at`, or on the ground `distance` metres ahead (ground not loaded yet is asked again once a step for up to a second, since 1.0). Returns the bait once this animal has chosen it, or none after 15 seconds of simulation, and logs why. Takes no item: the cost is your mod's. Any player can pick the bait up. On wherever a server world runs (`taming.native_bait`: a dedicated server, or a world a game hosts); in the main menu and in a joined game it throws naming the row and spawns nothing. In a server lab on build 27410843 (a dedicated server with a bot player), wild dogs chose, pursued and ate baits it placed, a petting step on one counted for the player, a player who is no admin picked one up through the game's own pickup, and none was left after a restart. In a real game that hosts its world (1.0's client pass) wild dogs chose and ate baits it placed and took petting steps on them; one dog that had made a step then ignored five baits, cause unknown. Not tried live yet: other animals, several players, many baits. |
| `NativeTaming.PetStep(creature)` / `PetStep(creature, by)` | one step made by the server: the animal plays its own synced pet sequence (the game's own, as a player's petting starts it; nothing is written), and the game counts the step 3.75 s later, consuming the bait (refused unless it eats its bait and needs steps). Lab-proven with a bot player (round 2). With `by`, the step is that player's: `by` is a player in game now (one who is not, who left or never joined, is refused `OwnerOffline` and nothing is played), named as they are in game, also where `taming.native_observe` is off. `PetStep(creature)` names nobody |
| `NativeTamingProgressEvent`, `NativeTamedEvent`, `NativeBaitEatenEvent` | the watch, every 5 steps while anyone listens (or a hook is set), on the server world's thread (never in a game client's main menu or a joined game): progress (a step, with who made it, or a startle), the farm transformation (with who tamed it), a bait the game finished, eaten to the end or taken by a step (below, **A finished bait**). It starts anew with each world a game hosts, so an animal is never read against another world's animal of the same id. Within a world it tells animals apart by their entity serial, not their id alone (below, **Which animal**) |
| `NativeTaming.Hook(creature, hook)` | a mod's hook on the game's own taming of its creatures: their steps, baits and tame, and what becomes of the tamed animal (below) |
| `NativeStep` in a definition | Kiln's attempt waits for the game's own count, so a mod chooses native, Kiln steps, or both |

**Placement.** An explicit `at` is used exactly, ignoring `distance`. Otherwise Kiln probes the ground
`distance` metres ahead (default 2.5) and places the bait 5 cm above the hit. Both paths use the animal's current
favourite and three-dimensional sensor range. The dog has 8.5 m and the goat has 10 m on build 27410843. The 8 m
item placement setting belongs to player use. The game checks line of sight and, beyond a short distance, the
animal's facing. It can choose a nearer eligible bait. See [the sensor trace](../../re/taming.md#11-placing-a-bait-the-game-senses-v1-bait-server-27410843-static).
The ground probe sees terrain and building voxels, not props: a bait aimed inside a statue or a brazier comes to rest on
top of it (seen up to 4.2 m high), where an animal may not reach it. Next to props, pass `at` yourself.

Kiln charges nothing. Mods decide cost and ordinary pickup remains available to every player. Only the requested
live animal naming this live bait completes the task with its id. Pursuit, eating and a taming step each require
separate evidence. Kiln observes a pending placement for 15 seconds of simulation. Failure returns none and logs
a reason such as `NotSensed`, `OtherBait`, `BaitGone` or `OutOfRange`. Cleanup removes only Kiln's own unclaimed,
pending transient spawn. Pickup, another animal's claim, a successful placement and reused entity ids are left alone.

**Ground that is not loaded yet** (since 1.0). Without `at`, Kiln casts one ground ray below the spot ahead of the
animal. At a spot nothing has read yet, that ray answers `NotLoaded`, even 10 m from a player, and the same spot has
ground two or three steps later (a hosted world, 1.0's client pass). So on `NotLoaded`, `BudgetExceeded` or
`FrameBudget` Kiln casts it again, once a server step, for up to a second of simulation. Before each ray it checks again
that the mod is loaded, the world is the same, and the animal is the same one, has chosen no bait and still has steps
to make, and it aims from where the animal is then. A ray that hits places the bait at once, in its step. Nothing is
spawned while it waits, and an unload ends the wait with none. Ground still not there after the second answers
`NoGround` with the ray's reason; any other miss answers at once, as before.

**Where it runs.** On the server world's own thread: a dedicated server's tick, or the thread of a world a game hosts
(it drives every mod while that world runs, so a server, both or client mod can place one there). A game client also runs
mods in its main menu and in a joined game: there `PlaceBait` throws (`taming.native_bait` waits for a server world) and
nothing is spawned. In a running world the row also waits until `spawn.world` (the world's save is loaded) and
`identity.entities` are on, and its reason names which. When a hosted world closes, its pending placements end with none
(`WorldEnded`) and Kiln touches nothing from the menu: the bait was transient and went with the world. At the world's stop
event, a placement still pending is removed on the world's own thread. The game never saves a bait; the restart check of
the lab is in [the research](../../re/taming.md#11-placing-a-bait-the-game-senses-v1-bait-server-27410843-static).

Server mods can change `tameable`, `tamingSteps` and `favoriteBait` in the [creatures registry](../modding/registries/creatures.md).
Changes apply to animals already in the world. Enabling taming requires a creature with the game's pet interaction
and farm animal support. The favourite must name a bait template. `PlaceBait` reads the animal's current settings on
each call. See [the taming research](../../re/taming.md) for the field mappings.

**Placement** (`taming.native_bait`, KILNX002). An explicit `at` is used exactly, ignoring `distance`. Otherwise Kiln
probes the ground `distance` metres ahead (default 2.5) and places the bait 5 cm above the hit; where the ground ray
finds no voxel data yet (`NotLoaded`, or the step's ray budget is spent), Kiln casts it again once a step for up to a
second from where the animal is then, charged to the calling mod. Both paths use the animal's current favourite and
three-dimensional sensor range. Kiln observes a pending placement for 15 seconds of simulation and returns the bait id
only once the animal's own sensor selects that exact entity, or none with a logged reason (`NotSensed`, `OtherBait`,
`BaitGone`, `OutOfRange`, `NoGround`). Cleanup removes only Kiln's own unclaimed pending spawn; a pickup, another
animal's adoption, a chosen bait, and reused entity ids are left alone. Runs on the server world's thread (dedicated
server or hosted world); throws in the main menu or a joined game.

**Who made a step** (`taming.native_observe`). The game keeps no owner, but while a step happens its own state names the
petting player ([docs/re/taming.md](../../re/taming.md) 9): the guest whose acceptance of the animal's offer is new
(`InteractionOfferRuntime.lastAcceptData`), and the player whose interaction sequence has the animal as its host
(`Actor.currentAction.triggerContext.interactionHostId`; the game's own `SyncedSequenceEvent` names that player as the one
who triggered the animal's pet sequence, whose `TameWildlifeEvent` is the step). The watch reads both while an animal
eats, and gives a counted step to the petter it saw within 10 s before it (each step needs its own petting). The pet
offer exists only while the animal eats, so an acceptance from before (an earlier petting, seen when the eating starts or
at the watch's first look) names nobody:
`NativeTamingProgressEvent.By`, `NativeTamingState.LastStepBy`. The tame names who made its last step
(`NativeTamedEvent.TamedBy`, `NativeTamingState.TamedBy`) and every player who made one (`NativeTamedEvent.StepsBy`).
`NativeTaming.PetStep(creature, by)` makes the server's step `by`'s. What counts is what Kiln watched: a step it did not
see (no listener, another world session, another animal that had the id) has no name, and a mod that needs an owner
decides with these.

**A finished bait.** `NativeBaitEatenEvent` (and a hook's `BaitEaten`) comes once the game itself ends the meal: the
animal ate the bait to the end (`Counted` false) or a step took it (`Counted` true: its progress rose as the bait went).
The game marks both in the animal's `DynamicWildlife.hasFullyAtenFoodBait`: it sets the mark then and keeps it until the
next meal starts, and a meal starts with it clear ([docs/re/taming.md](../../re/taming.md) 3 and 9.2). A bait that goes
away mid-meal without a step (a player picks it up, a mod removes it) leaves the mark clear and gives no event, whether
a player threw it or `PlaceBait` placed it. To see such a bait go, read the animal (`NativeTaming.Read`: its `Phase`
leaves `EatingBait` and its `Bait` turns none, with no event) or the pickup itself (`ItemsReceivedEvent`, `Kind` World,
with the bait as its `Source`). Through a time nobody listens the watch keeps what it saw, and a meal the game finished
then is posted at its first look after while the mark still says so; once the animal has begun another meal (it starts
with the mark clear), that one is not posted. On a build where Kiln cannot read the mark (kiln.types has no unique field
of that name), `taming.native` stays on and any bait gone mid-meal counts as eaten, as in 0.2.0-dev.33.22, and kiln.log
says so once. A finished meal and a step leaving the mark set are lab-proven (trial 5); the clear mark after a bait
taken away mid-meal is the static reading, not yet tested on a live server.

**Which animal** (since 1.0). The game reuses an entity id once its entity is gone, and the watch keeps what it saw of an
id from one look to the next (5 steps; it lists the wild animals again every 50) and through a time nobody listens. So it
checks each animal's entity serial: kiln.world's incarnation of the id (`world.entity_incarnation`, the same identity
`PlaceBait` checks). Another serial under the same id is another animal, and the watch sees it fresh:
- `NativeTamingProgressEvent` compares this animal's progress with what the watch last saw of this animal, never of one
  that had the id before. `NativeBaitEatenEvent` is a bait this animal was eating.
- `NativeTamedEvent` means the watch saw this animal go from wild to tamed. An animal it first sees tamed (one that took
  a gone animal's id, or a farm animal of the save) gets no tame event, and a hook's `Tamed` is not asked about it.
- `TamedBy`, `LastStepBy` and `StepsBy` are what Kiln saw of this animal: a new animal under the id starts with none, and
  a `PetStep(creature, by)` made for the animal that had the id names nobody.
- The same serial is the same animal, as before 1.0: `TamedBy` stays through a time nobody listens, and a change made
  meanwhile is posted at the first look after it (late, but this animal's).
- Where Kiln cannot read a serial (the row is off on this build, the read is busy, or the id has no incarnation: an
  entity from before kiln.world's ledger started, or one it forgot), the watch goes by the id alone, as before 1.0, and
  drops no event for it. Once it reads a serial for an animal, it keeps that one.
- A serial lives in one process's ledger and is never saved: after a load every animal has a new one. The watch starts
  anew with each world session anyway, and `TamedBy` is Kiln's memory of that session (the game keeps no tamer), so a
  load changes nothing a mod could read before.
- Within a session, an animal whose entity leaves the game's entity map and comes back (a dedicated server unloads a
  256 m area once every player is far from it, and loads it again when one returns) has a new serial, so it reads as a
  new animal. While anyone listens that is as before 1.0: a look that finds the id gone forgets it. Only while nobody
  listens did the id alone carry `TamedBy` over, if the animal came back under the same id. Not yet tested on a live
  server: whether it does, and whether the game ever updates a live animal's entry in place (kiln.world's ledger counted
  no such in-place update in the dev.33 labs).

**A finished bait.** `NativeBaitEatenEvent` (and a hook's `BaitEaten`) comes once the game itself ends the meal: the
animal ate the bait to the end (`Counted` false) or a step took it (`Counted` true: its progress rose as the bait went).
The game marks both in the animal's `DynamicWildlife.hasFullyAtenFoodBait`: it sets the mark then and keeps it until the
next meal starts, and a meal starts with it clear ([docs/re/taming.md](../../re/taming.md) 3 and 9.2). A bait that goes
away mid-meal without a step (a player picks it up, a mod removes it) leaves the mark clear and gives no event. To see
such a bait go, read the animal (`NativeTaming.Read`: its `Phase` leaves `EatingBait` and its `Bait` turns none, with no
event) or the pickup itself (`ItemsReceivedEvent`, `Kind` World, with the bait as its `Source`). Through a time nobody
listens the watch keeps what it saw, and a meal the game finished then is posted at its first look after while the mark
still says so; once the animal has begun another meal (it starts with the mark clear), that one is not posted. On a
build where Kiln cannot read the mark (kiln.types has no unique field of that name), `taming.native` stays on and any
bait gone mid-meal counts as eaten, as in 0.2.0-dev.33.22, and kiln.log says so once. A finished meal and a step leaving
the mark set are lab-proven; the clear mark after a bait taken away mid-meal is the static reading, not yet tested on a
live server.

**A mod's creature** (`NativeTaming.Hook(creature, hook)`). The events carry the animal's Kiln id
(`CreatureId`: a mod's creature block, `my-mod:fox`, when the animal is one, else its creatures registry id). A hook on an
id (an exact id, or a prefix with `*`; one hook per id, the most specific applies) gets the animal's steps
(`Progress`), its finished baits (`BaitEaten`) and its tame (`Tamed`), and decides what becomes of the farm animal:
`NativeTamedOutcome.Keep` (the default: the game's farm animal stays) or `Remove` (the mod made its own result, such as a
pet record, and Kiln removes the farm animal's body; a removal kiln.spawn refuses is logged, and the tame is still posted
once). A hook runs as the mod that set it (its `CurrentMod` and scheduler, never while it unloads), and one that throws
counts as the default (said in Kiln's log and the mod's). A creature runs the
game's taming when its body is a tameable wild animal's (the creatures registry's `tameable`); an enemy's body has no such
program.

```csharp
NativeTaming.Hook("my-mod:fox", new NativeTamingHook
{
    Progress = e => Log.Info($"{e.By} petted {e.Creature}: {e.After}/{e.Required}"),
    Tamed = e => e.TamedBy is { } who && MakeMyPet(who, e.Creature) ? NativeTamedOutcome.Remove : NativeTamedOutcome.Keep,
});
```

## Farm-animal produce (AnimalProduce)

Since 0.2.0-dev.32.37 (mod API 0.2.56). [docs/re/taming.md](../../re/taming.md) 10 has the research.

A tamed animal makes its produce on a timer: every 10 minutes a goat adds 1 Milk to its own inventory (up to 8), a
yak 1 Raw Wool, a turkey 1 Eggs, a capybara 1 Capybara Bristles (up to 10). Player-planted fruit trees refill the same
way (a date palm 4 Dates every 2 minutes). Players take the produce with the game's own interaction. The game's server
program counts each producer's time down and adds the produce when it runs out. It never adds more than the template's
maximum. The timer stands still while the animal is **Unhappy** (or dead). When an item does not fit, the game keeps the
whole refill back and tries again at every step. `AnimalProduce` exposes this loop as mechanism. Kiln hooks nothing in it.

| Call | What it is |
|---|---|
| `AnimalProduce.All(kinds)` | every producer in the world (default tamed animals; `ProducerKinds.Animals`, `Other` for fruit trees, `All`) |
| `AnimalProduce.Read(entity)` | one producer: its template, `Cycle` (its own or its template's), `TimeLeft` (the game's countdown now), `Items` (item, per cycle, max, how many it holds now, `DisplayName`), `IsTamed`, `ProducerKind`, `Paused`, `Position`, `DisplayName` |
| `AnimalProduce.SetTimeLeft(entity, left)` | the time to its next refill, as given (zero: at the game's next step) |
| `AnimalProduce.SetCycle(entity, cycle)` / `ResetCycle(entity)` | the animal's own cycle (the mod's layer; other animals of its kind keep theirs), from its next cycle |
| `AnimalProduce.Template(template)` | a template's produce: its cycle and items, as the game reads them now |
| `AnimalProduce.SetTemplateCycle(template, cycle)` / `SetTemplateItem(template, index, item, perCycle, max)` / `ResetTemplate(template)` | the template's defaults (the mod's layer over the game's data; kiln.gamedata): every animal of it from its next cycle |

Kiln has no speed factor of its own (owner 12-11: the API, not features); a speed rule is a few lines on `Read` and
`SetTimeLeft`:

### A speed of your own

```csharp
// "Farm animals produce 2 % faster per survivor", per base (Bases is Kiln.Blocks'). A new cycle shows as a time left that
// went up since your last look: divide it by your factor once, and keep what you wrote so you never divide twice.
readonly Dictionary<EntityId, TimeSpan> lastLeft = new();
void Look()   // from a tick handler, every few steps (every step for cycles of a few seconds)
{
    if (!AnimalProduce.Available || !Bases.Available) return;   // a server world
    foreach (var a in AnimalProduce.All())
    {
        var last = lastLeft.GetValueOrDefault(a.Entity, TimeSpan.MaxValue);
        if (a.TimeLeft > last && Bases.Of(a.Entity) is { } b)
            AnimalProduce.SetTimeLeft(a.Entity, a.TimeLeft / (1 + 0.02 * SurvivorsIn(b.Id)));
        lastLeft[a.Entity] = AnimalProduce.Read(a.Entity)?.TimeLeft ?? a.TimeLeft;
    }
}
```

- One write per animal per cycle. The first look after your mod starts (or after a load) takes the running cycles as they
  are; the next cycle of each gets the factor. To change a factor mid-cycle, set `TimeLeft * oldFactor / newFactor`.
- Look every step at an animal whose time left is under a second or so if you run very short cycles; otherwise a few steps
  of a new cycle pass at the game's pace before your write.
- Lab (`mods/tests/animal-produce-test`, this recipe at factor 2 and 3): the next goat cycle after a refill started at
  300 s; an own 4 s cycle at factor 2 refilled every 2.00 s; a date palm's 3 s template cycle at factor 3 refilled every
  second.

```csharp
// why does this goat give no milk?
if (AnimalProduce.Read(goat) is { Paused: true })
    Log.Info($"unhappy: {Animals.Find(goat)?.Needs}");   // Kiln.Creatures: Shelter, Sleep, Food
```

### Which API for what: AnimalProduce and Animals

Two APIs cover the game's tamed animals, both server only:

| Question | API |
|---|---|
| What does it produce, when is the next refill? Change the time, the cycle, the items (a speed rule of your own on these) | `AnimalProduce` (Kiln.Taming, this page) |
| Is it hungry, does it have a bed and a sheltered place, where is its home? Repair a hungry or bedless animal, give it a bed, move its home | `Animals` (Kiln.Creatures, [animals.md](animals.md)) |
| Is it tame yet, who tamed it? Kiln's own tamings | `NativeTaming`, `Taming` (this page) |

They meet at one point: **an animal with an unmet need is Unhappy, and an Unhappy animal produces nothing.** The game's
animal behaviour sets the animal's Unhappy state whenever one of its needs (`Animals.Find(e).Needs`: a sheltered bed,
sleep, food) is unmet, and the refill's timer stands still while it is set (`ProduceState.Paused`). So a mod that wants
produce makes sure the animals' needs are met (or repairs them with `Animals.Reset` / `AssignBed`); a shorter time does
nothing for an unhappy animal. Words: both APIs say *tamed animal* for the game's farm animals and pets (`IsTame`);
`ProduceState.ProducerKind` (tamed, wild, other) is not the animal's species (`AnimalInfo.Kind`: Goat, Yak...).

### How it works

- **What is a mod's goes with it.** An animal's own cycle and template edits are the mod's layers; Kiln removes them when
  the mod unloads. `SetTimeLeft` is the game's working state (no layer): it stays until the game's next cycle.
- **Per animal or per template.** The cycle can be an animal's own (kiln.creatures gives it a private copy of the
  template's produce settings, the game's AI set). What an animal produces is its template's: the game keeps the item list in the
  template, so `SetTemplateItem` changes every animal of that kind. A template edit does not reach an animal with its own
  cycle (`ProduceState.OwnCycle`).
- **An Unhappy animal produces nothing** (`ProduceState.Paused`). A tamed animal is Unhappy while a need is unmet (above);
  the game checks its needs only while a player is within about 150 m, so an animal far from every player keeps the state
  it had. A wild animal is Unhappy while the game's wildlife behaviour runs it, so wild animals do not fill their
  inventory before they are tamed. Its countdown stands still, so `SetTimeLeft` brings no refill
  while it is paused ([re 10](../../re/taming.md)). Fruit trees have no needs and never pause.
- **A zero cycle is refused**: the game reads a zero wait as "no timer" and never refills (re 10). Use `SetTimeLeft` (or a
  long cycle) to hurry or hold an animal.
- **Per base.** `Bases.Of(entity)` (Kiln.Blocks) names the base an animal stands in, so the mod chooses which animals
  count. Kiln does not decide which base an animal belongs to.
- **Clients.** The produce lands in the animal's inventory on the server. Players, vanilla or Kiln, see it as they see
  any inventory, through the game's own replication. The timer is server state only. Nothing new is sent.
- Capability `taming.produce` (server, while a world runs; it needs kiln.world and this build's reflection of the timer).
  `SetCycle`/`ResetCycle` also need `kiln.creatures`. `Template` and the template edits need `kiln.gamedata`.

### Saves

**The game's save does not keep a producer's time left.** The timer (`DynamicInteractionLootRefill`) is not one of the
component types the game's save writes: its save bit is off, as read from the running server ([re 10](../../re/taming.md)
"Saves"). A loaded producer has no timer, and the game gives it a whole cycle from its template (or own) wait at its first
step, whatever it had left before, whether the game or `SetTimeLeft` set it. The produce itself is an
ordinary inventory, saved with the animal or tree (which the game saves when a player placed it in a base).
Kiln saves none of a mod's settings either. What a mod does:

- **Set its values again when the world loads.** A speed rule of your own sees each producer's first cycle after the load
  as a new one (its whole wait) once it has looked once. Own cycles name entities, and entity ids are new at every load:
  set them again from the mod's own record (find the animals with `AnimalProduce.All()` once the world runs). Template
  edits stay set while the mod is loaded.
- **Keep progress over a restart itself, if it matters.** A mod that must not lose a running cycle (a long custom cycle,
  say) records each producer's `TimeLeft` with something that survives the load (its template and position, or its own
  world data through Kiln.Saves) and calls `SetTimeLeft` after the load. Otherwise a restart delays each producer by at
  most one cycle (10 minutes for the game's animals).

## Tests

- A mod's own tests (Kiln.TestKit): `kiln.Taming` is the real attempt engine on the kit's world and item costs.
  `Join(character)` puts a player in game, `Place(creature, at)` puts a creature there, `Give(player, item, count)` fills
  a slot (and returns its selection), `Hurt`, `NativeStep` and `Remove` change a creature, `Count` reads what a player
  holds. Feed steps take and refund exactly; tool wear and the game's own taming are not faked.

- Managed, offline (`managed/tests/Kiln.Taming.Tests`):
  - the engine against chapter 19e section 6's list: selections, replay, before-events and their order, finalization
    and the cost-free retry, timeouts and in-flight settlement, closed attempts, limits;
  - the refund policies, a bind that settles later, a world change;
  - the Pets binder;
  - the JSON compiler and its error paths;
  - NativeTaming over a made-up world;
  - AnimalProduce over a made-up refill (`AnimalProduceTests`): reads, names, `Paused`, the time left, an animal's own
    cycle and a template's defaults, repeated short times left, and the docs' speed recipe on Read + SetTimeLeft (each
    new cycle divided once).
- Lab with a LABBOT bot player, farm-animal produce (`mods/tests/animal-produce-test`, 12-11, server build 41bef056;
  [docs/re/taming.md](../../re/taming.md) 10; phase 1 33 PASS, 0 FAIL in runs 12 and 13): goats 317 m from the bot (where the game does not
  check their needs, so they stay happy) for the countdown, a time left ending in a refill and a whole cycle, three short
  times left in a row, a speed rule of the mod's own (the recipe above) on the next cycle, an own 4 s cycle at factor 2
  refilling every 2 s, a template's 6 s and +2 refilling by itself; a player-planted date palm refilling +2 every second
  (template 3 s, factor 3), a maximum of 0 as no limit; a farm goat and a wild goat next to the bot Unhappy and
  `Paused`, with no refill whatever Kiln writes. Phase 2 after a restart (the save) was inconclusive: the game saved none of the producers the lab
  could make (spawned, or placed with `Build.PlaceProp`, next to a Flame Altar); the save result rests on the type's save
  bit, checked in phase 1. Logs: `/mnt/Dongus/kiln-wave/dev32/out/small-apis-1210/animals/` (lab-run7 to lab-run13; run 13 in a world copied from a save, which held no producer of its own).
- Lab (`mods/tests/item-costs-test`, `mods/tests/native-taming-test`, player-free): the adapter against the real game,
  and the game's taming with the server petting.
- Lab with a LABBOT bot player, the game's own taming (`mods/tests/taming-flow-test`, round 2, 11-27, server build
  f0d824be; [docs/re/taming.md](../../re/taming.md) 9.4): the bot's thrown bait sensed, pursued and eaten, the pet offer,
  a step from the player's pet interaction through the game's `SyncedSequenceEvent` and one from `PetStep`, each named
  for the bot, and the farm transformation with `TamedBy` the bot (flow6: 10 PASS, 1 FAIL that was the check's own
  timing); a startle costing progress.
- Lab with two LABBOT bot players (the review of TAME-2, 11-27, server build f0d824be, run r5 22 PASS, 0 FAIL;
  [docs/re/taming.md](../../re/taming.md) 9.5): two dogs tamed in one session; a step from one player's petting and the next from the other's accepted offer, each named for its player, the
  tame `TamedBy` the second with `StepsBy` both; `NativeTaming.Hook` answering `Remove` took the farm animal away; a
  `PetStep` for a player not in game refused, nothing played; the second dog tamed by `PetStep(dog, player)` and kept
  (`Keep`); the player's interaction host cleared once the pet
  interaction ends; stack refunds into a cost slot that holds another item, or is full, given where the game puts them.
- Lab with a LABBOT bot player as the tamer (`mods/tests/taming-review-test`, 15 PASS, 0 FAIL on 11-27, server build
  f0d824be): a taming defined in `OnLoad` before any world, the `tamings` blocks of a data file, `PlaceBait` refused, Kiln's
  steps end to end with the pet summoned next to its owner and the wild body removed, an escrow refund given back once
  (`AlreadyRefunded` for a second request), a roster filled during the attempt refused before the last cost.
