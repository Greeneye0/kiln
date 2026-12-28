# Kiln.Pets: the pet framework

Since 0.2.0-dev.32. Managed service `Kiln.Pets`; native safety table `kiln.pets` v1 in `kiln-creature-control.dll`
(`native/core/abi/services/kiln_pets.h`), beside the creature control broker it uses. Design: dossier chapter 19d.

Kiln provides the framework for pet mods: it makes pets possible and does not decide what a pet is. Players see nothing new until they run a mod that uses it. Kiln ships the mechanisms: durable owned records, the
broker's leases on a pet's body, the lifecycle and its events, the revive channel and its cost receipts, the owner's
view data and the built-in bar, and typed definitions. **Every behaviour choice is the mod's**, declared in its
`PetDefinition` (or `PetBlock`) or decided through the API and events. Where a mod says nothing, Kiln's default is the
safe one: every player protected, a downed pet a bodyless recovery anchor.

Author guide: [modding/pets.md](../modding/pets.md). Sample: `mods/samples/PetsSample`.

The game's own tamed farm animals and pets (their needs, feeders, beds and homes, and the pick-up/put-down repair)
are `Animals` in Kiln.Creatures: [animals.md](animals.md) (since 0.2.0-dev.32.37).

## The choices, and where a mod makes them

| Choice | Where | Kiln's default |
|---|---|---|
| Which creature the body is | `PetDefinition.Creature`: a `creatures` registry id (`game:enemy_wildbeast_wolf_earlygame`) or a creature block (`<mod>:<name>`) | none (required) |
| Level and size | `PetLevelPolicy`: fixed, the owner's at grant/tame, the owner's at each summon; scale 0.25..4 | fixed 1, scale 1 |
| How it follows | `PetMovementPolicy`: Kiln's walk-only routes or the game's guard; follow, run and catch-up distances, stuck time, catch-up on/off | routes, 3 m, run past 10 m, catch up past 60 m or 5 s stuck |
| Who it may harm, who may harm it | `PetTargetPolicy`: the hostile creature factions (never Player, AutomatedPlayer, PlayerAlly or FarmAnimal: `Define` refuses them); PvP off, or by the mod's rule (`Pets.SetHostile` pairs) | PvP off; Fogger, Vukah, Scavenger, WildBeast, Skeleton, Cyclops, Drak, Ancients |
| What a downed pet is | `PetDownedPolicy.Outcome` (recovery anchor, absent, released); per pet in `PetDowningEvent` | a recovery anchor where it fell |
| Revive: allowed, channel, range, health, cost, what cancels | `PetRevivePolicy`; a refusal per attempt in `PetRevivingEvent` | allowed, 3 s, 3 m, half health, free, movement and damage cancel |
| How many | `PetLimits` (`Limits`; JSON `limits`): records per character, live per character, live per world | 32, 1, 16 |
| What the owner's HUD shows | `PetHudPolicy` (bar row, anchor marker) per definition; `PetsClient.Configure` per player; or a HUD of the mod's own from `PetsClient.Snapshot` | bar and marker on |
| Who gets a pet | `Pets.Grant` (a reward, a quest, a command); taming (19e) when it lands | none |
| Attack, assist, defend | `Pets.Command(..., PetOrder.Attack, target, ...)`: the mod decides when; Kiln checks the target rule | Kiln never attacks by itself |

Every time on this page and in a definition (the revive channel, stuck and repath times, a new body's 5 s to get ready,
the owner's view's rates) is the game's own world clock. In C# a duration is a `TimeSpan` (`ChannelDuration`,
`RepathInterval`, `StuckAfter`, `PetSnapshot.ReviveElapsed`), as in Npcs and the registries; blocks/*.json keeps numbers of
seconds (`channelSeconds`, `repathSeconds`, `stuckSeconds`). It runs on that clock whatever the server's step rate (a dedicated server
steps 15 to 25 times a second). A paused world's clock stands still. The stuck and no-route times count each step at most
0.25 s: a server stall (a long save, a loaded host) moves nothing, so it is no stuck time and teleports no pet.

Not possible yet, with what it would take:

- **A decorative body without collision, or one that outlives a logout** (the body left lying is a server entity that
  collides, [below](#a-body-left-lying-petdownedoutcomebody)).
- **Flying pets**: wait for riding's flight (walk-only routes now; fly, jump, swim and door segments are refused).
- **Wildlife and farm pets that fight**: they walk and stay ([below](#wildlife-and-farm-pets-and-adopting-a-creature)),
  but have no combat AI.
- **Pets that cross worlds** (the portable `Carried` scope): records are world-local.

## Records

One record per pet, kept per character in the world's save (scope `service/kiln.pets/character/<character>`, staged
and committed with the world's other mod data). A random `PetId`, the definition id, two axes and the owner's wish:

- `PetLife`: Ready, Downed, Released (a tombstone until a committed save holds it, then it goes).
- `PetPresence`: Absent, Live (a body), RecoveryAnchor (a downed pet's spot: no entity, no collision, never a target),
  Retiring.
- `PetTransition`: what is happening (Spawning, Downing, Dismissing, Reviving, Releasing); requests meanwhile are `Busy`.
  They are too while the body of a pet whose owner or mod left is not gone yet (a rider getting off).
- `WantsSummoned`: set by Summon, cleared by Dismiss, kept through logout (the next login brings the pet back; a downed
  one comes back as its anchor, never its health). One that a mod dismisses as its owner joins stays away. One whose place
  another summon took by then (`Capacity`) stays away too; its wish is kept for the next login.
  One that finds no safe ground at once (the land around a player who just appeared may not be loaded yet), or whose
  owner's level cannot be read yet, is tried again every 2 seconds while its owner is in the game; the log says why it waits.

Saved: id, definition, life, wish, order (an attack order is saved as follow), level, health share, last maximum,
the pet's own maximum when it has one, anchor, state revision. Never saved: bodies, leases, targets, transitions, the HUD. A record whose definition is not
defined in this session stays as it is (dormant), never erased. A document of a newer Kiln is kept and never
overwritten (`RecordsUnreadable`); a single record that does not read (or names a pet another character holds) is
written back as it was.

**Revisions.** `StateRevision` rises once per change (not per event); every event of one change carries it.
`DurableRevision` is the revision the last committed save's bytes hold: Kiln reads it out of exactly what each staging
serialized, and the final snapshot staging re-reads every body first, so a pet that took a lethal hit in the step
of the save, or whose down is still retiring its body, is written Downed (and settles with that same revision), never
Ready. A failed save acknowledges nothing (`PetRecordCommittedEvent` says when it moves).

## The life of a pet

| Request on | Outcome | Events |
|---|---|---|
| Ready, absent: Summon | a protected body 2-4 m from the owner at its kept health, following | TransitionChanged, (CommandChanged), Summoned |
| Ready, live: Summon | nothing (idempotent) | none |
| Ready, live: Dismiss | the body retired, its health kept | TransitionChanged, BodyRetired, Dismissed |
| Downed, absent: Summon | its anchor next to the owner: no body, no heal | RecoveryAnchorChanged, Summoned |
| Downed, anchor: Summon | re-anchored only past 3 m | RecoveryAnchorChanged |
| Downed: Dismiss | the anchor hidden, never healed | RecoveryAnchorChanged, Dismissed |
| Downed, anchor: Revive | the channel, then a new protected body | ReviveStarted, Revived (or ReviveCanceled) |
| any: Release | a body retired first; then a tombstone | (TransitionChanged, BodyRetired,) Released |
| a lethal hit, fall or health loss | the guard latches, the body is retired, then the definition's outcome | TransitionChanged, BodyRetired, Downed (, Released) |
| the body gone by itself | down, never rebuilt by itself | BodyLost, Downed |
| protection lost | the body retired | TransitionChanged, ProtectionLost, BodyRetired, Downed |
| logout, world end | requests and channels end; bodies retired; the wish kept | BodyRetired / RecoveryAnchorChanged |

`PetDowningEvent` comes before a down settles: its `Outcome` starts as the definition's and a handler may choose another
for this pet; the down itself cannot be refused. `PetDownedEvent` comes only after the combat body is gone.

## The API

```csharp
[ServerOnly, TickThreadOnly] public static class Pets {
    PetDefinitionResult Define(PetDefinition definition);                     // pets.definitions (tick thread; any thread before a server world runs)
    PetDefinition? Definition(string id); IReadOnlyList<PetDefinition> Definitions;
    IReadOnlyList<PetSnapshot> Of(CharacterKey owner); IReadOnlyList<PetSnapshot> Of(PlayerRef player);   // pets.records (a player not in game: empty; offline records by CharacterKey)
    PetSnapshot? Get(PetId pet);
    Task<PetResult> Grant(PlayerRef owner, string definition, PetRequest request);   // in game, as every request
    Task<PetResult> Grant(CharacterKey owner, string definition, PetRequest request); // a character, also offline
    Task<PetResult> Summon(PlayerRef owner, PetId pet, PetRequest request);    // pets.summon
    Task<PetResult> Dismiss(PlayerRef owner, PetId pet, PetRequest request);
    Task<PetResult> Command(PlayerRef owner, PetId pet, PetOrder order, EntityRef target, PetRequest request); // pets.follow (+ pets.fight for Attack); may wait for the body
    Task<PetResult> Revive(PlayerRef owner, PetId pet, PetRequest request, ItemSelection? selection = null);  // pets.downed
    Task<PetResult> CancelRevive(PlayerRef owner, PetId pet, Guid reviveRequest, PetRequest request);
    Task<PetResult> Release(PlayerRef owner, PetId pet, PetRequest request);   // pets.records
    void SetHostile(CharacterKey a, CharacterKey b, bool hostile); bool IsHostile(CharacterKey a, CharacterKey b); // pets.fight
    IReadOnlyList<CharacterKey> HostileTo(CharacterKey character);           // the declared duels of a character
}
```

- **Requests** carry a request id (`PetRequest.New()`, `PetRequest(RequestId, ExpectedStateRevision)`: the one request
  shape of Kiln.Pets and Kiln.Taming, whose `TamingRequest(RequestId, Token)` is the same idea; Kiln.Items' `ItemCosts`
  takes the request id beside the `ItemSelection` it expects); `PetResult.RequestId`, `PetChange.RequestId` and
  `PetSnapshot.ReviveRequest` carry it. A retry with the same id gives the first answer for 10 minutes; the same id for another request is `RequestConflict`
  (an entity the request names, an adopted creature, an attack's target, a revive's selection, is compared by
  `EntityRef`'s same-entity rule since 1.0: a resend that captured it again while kiln.world had no answer for it,
  serial 0 against its incarnation, is the same request; another serial of it is another request); a nonzero `ExpectedStateRevision` that moved on is
  `StaleRevision` (nothing changes). Requests start at the next step and complete when they settled.
- **The error rule:** a bad argument throws `ArgumentException`; an off row throws `KilnUnavailableException` naming it;
  a refusal is `Ok = false` with a reason, and the reason's first word as a value, `PetResult.Refusal` (`PetRefusal`:
  `Busy`, `NotOwner`, `OwnerOffline`, `AlreadyReleased`, `Capacity`, `NoSafeGround`, `GroundNotLooked`, `BodyNotReady`, `ControlRefused`,
  `ProtectionUnavailable`, `TargetProtected`, `RecoveryNotSummoned`, `OutOfRange`, `CostUnavailable`, `RefusedByMod`,
  `CanceledNoCost`, `CanceledCostCommitted`, `ReviveFailedCostCommitted`, `UncertainCommit`, ...; `Other` for a word a
  later Kiln adds). Decide by `Refusal`, never by the text: `if (r.Refusal == PetRefusal.Capacity) ...`. Kiln.Taming's
  `TamingRefusal` uses the same word for the same meaning. A refusal after a cost was taken carries its receipts
  (`PetResult.Costs`, Kiln.Items' `CostReceipt`): no refund is invented.
- **A place beside the owner** (summon, anchor, revive, catch-up) is looked for with voxel rays, of which the server
  answers 64 a step for all mods together. Since 0.2.0-dev.33.28 a search that they run out on goes on in the next step
  (up to 2 s), so `NoSafeGround` means that every spot was looked at and none would do. When a pass finds no spot
  because land it looked at is not loaded yet (for example right after a player joins), a summon, anchor or revive waits
  and looks again every 0.25 s for up to 8 s, while a spot that is loaded and unsafe is refused with `NoSafeGround` at
  once. A summon waiting for ground ends if the player leaves (`OwnerLeft`), dismisses (`NotSummoned`, and the dismiss
  succeeds) or releases (`AlreadyReleased`) the pet, the mod unloads (`DefinitionUnloaded`), or the world stops
  (`WorldEnded`). A search that never got through because queries stayed used up or the ground stayed unloaded is
  `GroundNotLooked`: nothing is known about the ground, and the same request can be made again.
  Since 0.2.0-dev.33.36 ground with a hazard (tar, lava, deadly fog) comes last: a safe spot first (also a crowded one),
  then a spot whose edge touches the hazard, and only then one on it (not yet seen in a real game).
- **Revive:** quoted before anything starts (`ItemCosts.Check`, a read: nothing moves); a mod may refuse (`PetRevivingEvent`); the
  channel runs in simulation time (leaving range, the owner leaving or going down always cancel; moving past
  `MaxOwnerDisplacement` and being hurt when the definition says so); at completion everything is checked again, an inert
  preview body is prepared (invulnerable, harmless), the cost is taken exactly once, and only then is the pet Ready and
  Live. A channel cut by a logout or an unload once its debit was submitted waits for the exact receipt and answers
  `CanceledCostCommitted` with it. When the server world ends meanwhile, the answer is `WorldEnded`, also with that
  receipt (`Costs` empty: nothing was taken); the pet stays downed. The wait is at most 25 s: a cost with no receipt by
  then (a hosting client back in its menu settles none until it hosts a world again) is answered as not known, with an
  uncertain receipt that holds the debit's `RequestId`; an `ItemCostSettledEvent` of that id still tells what it did when it
  settles later. The cost goes through the exact-cost adapter
  (`kiln.item_costs`, Kiln.Items' `ItemCosts`, [item-costs.md](item-costs.md)): `ItemCosts.Take` from one slot, all or
  nothing, under one request id per revive request and world. One way to pay: the definition's `PetRevivePolicy.Cost` says what a revive costs, and the
  request's `selection` (Kiln.Items' `ItemSelection`) only says which slot pays it (as `Taming.Advance` takes the slot that
  pays a feed step): the owner's plain stack of the cost's item holding at least the cost, and only that slot pays; with none, the first slot holding a plain stack of the
  whole cost pays (`ItemCosts.Choose`: a cost split over two stacks is not taken). An uncertain receipt (a fault inside the
  game's change) answers `UncertainCommit` with that receipt and the pet stays Downed.
- **A request always ends.** A fault of Kiln's or the game's inside a request under way is tried again for a few steps;
  then the request ends, the body it was making goes and the pet is as it was, never left busy: `Failed` (a revive: nothing
  was taken), `ReviveFailedCostCommitted` or `UncertainCommit` with the receipt after the debit, `RetireFailed` for a
  dismiss or release (the pet keeps its body) and for a revive whose lying body cannot be removed (nothing was taken). A logout or an unload while a summon's body is being made ends it the same
  way (`OwnerLeft`, `DefinitionUnloaded`), and the pet is summoned again at the next login when its owner wanted it out.
  A fault in reading, holding or moving one pet's body outside any request is logged once and stops nobody's requests.
- **The live limits** (`PetLimits.LivePerCharacter`, `LivePerWorld`) are looked at when a summon starts; a revive looks at
  `LivePerCharacter` when it starts and when its channel completes, and its pet counts as live from then on.
- **Events:** every change is a `PetChangeEvent` (subscribe to the base for all): Granted, TransitionChanged, Summoned,
  Dismissed, CommandChanged, RecoveryAnchorChanged, BodyRetired, BodyLost, Downed, ReviveStarted, ReviveCanceled,
  Revived, Released, StatsChanged, ProtectionLost. Also `PetDowningEvent` (the outcome), `PetRevivingEvent` (cancelable),
  `PetRecordCommittedEvent`, `PetControlChangedEvent` (the broker's lease states of a pet: a body's final base lease, once
  it is the pet's, comes first with `Before` null), `PetDefinitionChangedEvent`.
  Server tick thread, after the change settled; a handler's own request runs at the next step.

## A maximum of health for each pet

Since 0.2.0-dev.33.28 one pet can have a maximum of its own, higher or lower than its creature's: a horse bred strong, a
young animal, a number your mod rolled when the pet was tamed.

```csharp
using Kiln;

if (!Capabilities.Is(Pets.RecordsCapability)) return;   // records are kept on the server only
PetResult r = await Pets.SetMaxHealth(player, pet, 450, PetRequest.New());
if (!r.Ok) return;   // nothing changed
// r.Pet.OwnMaxHealth 450, r.Pet.HealthMax 450, r.Pet.Health: the share it had
r = await Pets.SetMaxHealth(player, pet, null, PetRequest.New());   // its creature's own again
if (!r.Ok) Log.Info($"still 450: {r.Reason}");
```

- **Kept with the pet.** It is in the record: it holds through dismiss, summon, revive, a logout, a server restart and a
  change of the creature's own number (level, player count, another mod's edit).
- **The share stays, the plain number moves.** A pet at half health stays at half, whatever the maximum becomes: at 50 of
  100, a maximum of 300 makes it 150 of 300, and back at 100 it is 50 again. Changing the number never heals or hurts.
- **A body that is out has it at once**, and every player's health bar shows it (the game's own modifier,
  `Combat.SetMaxHealth`). Another mod's `Combat.RaiseMaxHealth` of the body still counts: the highest value wins.
- **Readable:** `PetSnapshot.OwnMaxHealth` (null: its creature's) on the server; the owner's game has `HealthMax`.
- **Refused, with nothing changed:** `NoHealth` (the game's peaceful wildlife has no health), `Unavailable` (this game build
  has no max health Kiln understands, capability `combat.max_health`), `BodyNotReady` (ask again), `Busy`, `BodyDowned`.
- A Kiln before 33.28 keeps such a pet and brings it out with its creature's number; if it writes the record again, the
  value is gone.

## A body left lying (PetDownedOutcome.Body)

19d chapter 8 O2, since PETS-2: a mod may leave a body lying where its pet fell (`Downed.Outcome = Body`, or per pet in
`PetDowningEvent`); the bodyless recovery anchor stays the default. The down itself is unchanged: the combat body is
retired (guarded, never killed: no loot, no XP, no death event). Then a **decorative body** of the same creature is made
at the anchor through the same spawn as a pet's body (transient, never saved), bound to the broker with its PetStay
lease only (the game's AI off, no SteeringAgent, never replaced or activated) and to the native guard as a Staging row
(every hit on it or by it denied, never a semantic down), on no side (faction Environment, so no creature targets it).
Each step Kiln holds it still in the engine's **Dead** animation state (`ActorInput.defaultAnimationStateId` =
`0x5E840C07`, Kiln.Blocks' `AnimState` "Dead", with zero move input) while its lease drives it. `PetSnapshot.DownedBody`
names it. It goes (quarantined, then destroyed) the step its pet stops lying at that anchor: a revive (it goes first, and the
revived body's placement waits up to 3 s for the parts the game made with the creature, such as a wolf's hookshot and
weak-spot entities, to leave the spot; a revive that fails after that lays a new one down), a dismiss, a release,
a re-anchor, the owner leaving, the definition's mod unloading, the world ending. It also goes the step it stops being
inert, and the pet keeps its bodyless anchor: its guard row withdrawn (decisions.native_guards off), its lease ended by the
broker, or the body dead. One the world loses (another mod destroys it, a cleanup) is retired all the same, so its guard
row and broker binding never stay for the next creature that gets its entity id. Where no decorative body can be made (no
spawn, no broker lease, no guard row) the pet keeps its bodyless anchor (kiln.log says why). It is a server entity, so every player sees it, with or without Kiln. Not
possible yet: a body with no collision (players bump into it as into the creature), and a decorative body that persists
over a logout (it comes back only with the next down). A real client must still show that the creature's graph lies
down in its Dead state (the lab proves the state is written and held, not how it looks).

## Wildlife and farm pets, and adopting a creature

Since PETS-2 a pet's creature may be an enemy, wildlife or a farm animal of the creatures registry (kiln.creatures'
kind; no boss, villager or creature of no known kind: `CreatureUnsupported`). A wildlife or farm body is spawned, guarded
and leased like any other: the broker's PetFollow removes its SteeringAgent (its wildlife program steers through it), so
Kiln's follower walks it; it has no enemy AI, so the broker needs no AI-off layer for it. It never fights: an attack order
answers `CannotFight` (no lease, no threat), and `EngineGuard` (the game's enemy guard) is refused (`CreatureUnsupported`)
at `Define`, or, for a definition made before the creature catalog could be read (a mod's `OnLoad` on a dedicated server),
when a body is first made (summon, revive) and by `Pets.Adopt` before anything changes. The
native hit rule protects it as any pet. The game's peaceful wildlife (a tameable dog, lab r2) has **no Health component**:
its body is ready once its lease is, shows no health (0/0) and is never downed by a reading of its health (only a lost
body, the engine's dead flag or a latched down count); the native death guard, which works on Health, has nothing to
guard there. Lab r3 (out/pets-2): a wild dog tamed by the game's farm transformation, adopted, summoned under PetFollow,
caught up from 97 m to 2 m, `CannotFight` on an attack order. Since PETS-3 Kiln ships measured clearance profiles for
the game's wildlife and farm bodies ([below](#wildlife-and-farm-bodies-pets-3)), so such a pet walks beside its owner
instead of only catching up: PETS-3's bot lab walked a tamed dog beside the bot through a 2 m gap, an S-bend and a door,
and it caught up only where its profile has no route and when the owner went far.

`Pets.Adopt(owner, definition, creature, request, options)` makes a pet record over a creature in the world: a wild or
farm animal its owner tamed, or any creature a mod gives a player. Checks, in order, before anything changes: the
definition (`DefinitionUnknown`), the owner in game, the definition's creature (`CreatureUnknown`, `CreatureUnsupported`),
the creature there (`SourceGone`), no player (`NotACreature`), no pet's body (`AlreadyAPet`), alive (`SourceDead`), the
definition's creature or one its `AlsoTakes` names (`CreatureMismatch`), the owner's caps (`Capacity`, as Grant). Then the record (Ready,
`PetGrantedEvent`, the creature's share of health with `KeepHealth`), the creature's own body removed with `RemoveSource`
(kiln.spawn; a failure is logged and the record stands), and the pet queued for a summon with `Summon` (a refused summon
leaves it Ready). Kiln.Taming's `TamingDefinition.Pet` still grants and summons on its own (its binder); the game's own
taming records no tamer, so a mod adopts on `NativeTamedEvent` by its own rule (or on the attribution Kiln.Taming may
give).

### A creature itself as the pet's body (since 0.2.0-dev.33.28)

`Pets.SummonInto(owner, pet, creature, request, options)` makes a creature that is in the world the body of a pet its
owner keeps: the same entity, no second body and no moment without one. `PetAdoptOptions.KeepBody` does the same for a
creature that becomes a new pet.

```csharp
if (!Capabilities.Is(Pets.RecordsCapability)) return;
if (!Capabilities.Is(Pets.SummonCapability)) return;
// a wild horse the owner has just won over: it stays where it is and is theirs
PetResult r = await Pets.Adopt(player, "war:horse", horse, PetRequest.New(), new PetAdoptOptions { KeepBody = true });
if (!r.Ok) return;   // nothing changed: no record, and the horse is as it was
// with that pet put away, another horse can become its body
PetResult away = await Pets.Dismiss(player, r.Pet!.Id, PetRequest.New());
if (!away.Ok) return;
PetResult taken = await Pets.SummonInto(player, r.Pet.Id, other, PetRequest.New(), new PetSummonIntoOptions { KeepHealth = true });
if (!taken.Ok) Log.Info($"the other horse stays as it was: {taken.Reason}");
```

- **What happens.** The creature is held first (the broker's preparation lease: its AI and steering off), then guarded,
  put on the players' side at the pet's level and scale, and made live as a summoned body is. The pet keeps its own share
  of health unless `KeepHealth` (for `KeepBody` the default is the creature's share, for `SummonInto` the pet's own). The
  call answers once the body is live. A refusal or a failure on the way lets the creature go as it was; nothing destroys
  it. One exception: a creature of the plain template taken for a creature block's pet gets that block's changes, and keeps
  them if the taking fails after that (rare: its body never became ready).
- **Further creatures (`AlsoTakes`).** A definition (`PetDefinition.AlsoTakes`, `PetBlock.AlsoTakes`, JSON
  `"alsoTakes"`) may name further creatures whose living body its pets take, each as `Creature` is named: a wild horse
  for a pet whose own creature is the tame one. Empty by default. A creature named there must be
  defined before the pet, as `Creature` must. Such a body stays what it is: Kiln gives it no variant
  and no scale of the definition; its side, level (the pet's, at most that creature's highest), own maximum and share of
  health are set as on any taken body, and `SetFree` gives back what it had. The next body (dismiss and summon, restart,
  revive) is made of `Creature`. A creature block is recognised by its variant, so another block on the same template is
  not it, nor is the plain game creature under it. A name Kiln does not know is a definition error ending in
  `(alsoTakes[n])`, and so is a creature such a pet cannot be (a boss; wildlife under `EngineGuard`; no brain under
  `Brain`). While such a body is the pet's, an attack order goes by what it can do (`CannotFight` on wildlife) and it
  walks with the path clearance of the definition's creature. The snapshot names no creature:
  `CreatureVariants.Of(pet.Body.Id)` says which block it is.
- **Which creature.** The definition's creature or one of `AlsoTakes`, alive, no player, no pet's body (`CreatureMismatch`, `SourceDead`,
  `NotACreature`, `AlreadyAPet`, `SourceGone`). `CreatureSaved`: the game saves it with the world (no `DoNotSave`), so a
  restart would bring it back beside the pet. `CreatureLinked`: something else removes it: a life
  time, the entity it belongs to, one of the game's spawners (boss arenas and quests too), a Kiln quest's step or the
  creature that summoned it. A creature a mod spawned with the transient flag is neither. Two that Kiln cannot tell: a
  quest step's creature with a tag of the mod's own, and one tracked with `Summons.Track` (call `Summons.Release`
  first). Bosses, villagers and unknown kinds cannot be a
  pet's creature at all (`CreatureUnsupported`).
- **The pet.** `Downed` (a downed pet gets a body by its revive only) and `AlreadyOut` (it has a body) refuse. The owner's
  live limits apply, creatures being taken included (`Capacity`).
- **Leases.** `ControlRefused`: another owner holds a lease of the creature. A mod that drives it releases its own lease
  before the call, in the same step. A creature block with a brain of its own holds one for as long as the brain runs.
- **The mod that spawned it** must forget it: its despawn-on-unload no longer applies (a creature block's variant spawn),
  and a timer or a list of the mod's that removes it would take the pet's body (the pet then counts as downed).
- **Loot and AI.** While it is a pet it is never marked dead, so it drops nothing and gives no experience; the game's AI
  is held off as on any pet.
- **Saved state.** The body is never saved. The pet is in its owner's record: after a restart, and after a dismiss, its
  summon makes a new body of the definition's creature. What a mod stored on the entity goes with the entity; Kiln.Pets
  stores nothing there.

### Setting a pet free (since 0.2.0-dev.33.28)

`Pets.SetFree(owner, pet, request)` is the other way round: the pet's body stays in the world as a creature of no player,
the same entity, and the record is released.

```csharp
if (!Capabilities.Is(Pets.SummonCapability)) return;
PetResult r = await Pets.SetFree(player, pet, PetRequest.New());
if (!r.Ok) Log.Info($"not set free: {r.Reason}");
// PetReleasedEvent.FreedBody is the creature; a released pet with a removed body has none there
```

- **The body** gets back the side it was on, the game's AI and its own maximum health (the pet's own number is let go, the
  share of health stays). A creature that was taken over also gets its own level and size back; one Kiln made keeps the
  pet's. It keeps its creature variant. A creature block's brain does not start again by this.
- **The record** is released as by `Release` (a tombstone). Events: `PetReleasedEvent` with `FreedBody`; no
  `PetBodyRetiredEvent`, nothing was removed.
- **Items.** Kiln.Pets holds none. What a mod keeps for the pet (armour, a saddle, a name of its own) is under the pet's id
  in the mod's data: give it back to the player in the `PetReleasedEvent` handler, and take what it attached off the body.
- **Saved.** The freed creature is in no record and is never saved: after a restart it is gone.
- **Refusals.** `NotSummoned` (no body: use `Release`), `Downed`, `BodyDowned`, `ControlRefused` (somebody rides it).

## Bodies, the broker and following

A body is spawned transient (never saved), on the players' side, at its level and scale, and bound in the same tick to
both the broker (a **PetStay preparation lease**) and the native guard (a **Staging** row: invulnerable, harmless, never
a semantic down). It is the pet's only once the broker's same-owner replacement to the final base role is Active
(`PetFollow`, or `EngineGuard` for that movement mode) and its health is initialized (5 s, else `BodyNotReady` and the
body goes; a summon with nobody near fails that way, and the pet is not downed for it). Orders move the base lease (Follow, Stay) or add a `PetCombat` lease above it. A rider's `Ridden` lease (a
mount service, another owner) preempts the pet's leases without a loss; the broker resumes the base lease after the ride
with a new transition sequence; an order during the ride commits with its lease waiting. A lease of the pet's that ends
without its asking is lost control: the body is retired and the pet goes down (never left as a wild creature).
What a body's setup and orders change in kiln.creatures (its faction, level and scale, an attack order's held target)
is the defining mod's change, as every creature change is a mod's: Kiln.Pets makes it as that mod, and a pet no loaded
mod defines gets no body (`BodyRefused`).

**A pet in the air.** Kiln.Pets walks a pet and never flies it. A mod flies its own pet by taking its body (`PetSnapshot.Body`)
with a `Ridden` lease, as a ride does: the pet's lease waits, nobody walks it or puts it next to its owner, and after the
release it follows again. Land it first. An example:
[flying without a rider](creature-control.md#flying-without-a-rider).

**An order may wait for the body** (since 0.2.0-dev.33.28; before, a Follow or Stay then cost the pet its body after 5 s). The game
makes a body ready for gameplay only while a player is near it, and the broker grants an input lease on a ready body only.
- **What waits:** an order that takes another lease while the body is not ready: Follow after Stay, Stay after Follow, an
  Attack. It is accepted: `Pets.Command` answers Ok, `RequestedOrder` is the new order and `PetCommandChangedEvent` comes at
  once. The lease the pet has goes on holding the body, Kiln looks once a second, and the newest order wins. A brain pet's
  orders move no lease and never wait. An order that ends a fight ends it at once, wherever the pet is: the game's AI goes
  off, and the base lease waits for somebody near the body.
- **A far pet told to follow comes** as any far pet does (`AllowCatchUp`, `CatchUpDistance`): it is caught up to its owner,
  its body gets ready there and the order is carried out. So does one whose fight ended far away. Without catch-up, or
  without ground beside the owner, it waits where it is. One told to stay stays.
- **What ends the wait:** the next order, somebody near the body, and everything that ends the body (dismiss, release, logout,
  the mod's unload, the world's end, a death), all at once. A waiting attack ends on follow when its target is gone, and when
  the target is protected by the time the pet could start. Nothing waits across a save: a summoned pet follows.
- **What a mod sees:** `PetSnapshot.OrderState` (since 0.2.0-dev.33.28, [below](#what-the-order-is-doing)). The leases tell the same:
  `PetControlChangedEvent` with an Active lease of the order's role (`PetStay`, `PetFollow`, `EngineGuard`, `PetCombat`)
  says that the lease is granted. While it waits, a base lease is at most reported Pending once, never Failed.
  `Creatures.Of(pet.Body.Id).Inspect()?.Ready` says before an order is given whether the body is ready.
- Kiln logs a line when an order starts to wait, after 1, 2, 4, ... minutes of it, and when it is carried out.

Retiring a body quarantines it first (every lease, a rider's too, loses authority at once, its root is denied), gives a
rider two steps to get off, then destroys it; the broker retires its rows when it sees the body gone. Every try of a
dismiss, release or logout retirement reads the wounds again: a down latched in between is a down.

### What the order is doing

`PetSnapshot.OrderState` (server) and `PetViewEntry.OrderState` (the owner's game), since 0.2.0-dev.33.28, never saved:

| `PetOrderState` | When |
| --- | --- |
| `None` | No live body: not summoned, down, or on its way out. |
| `CarriedOut` | The lease the order takes holds the body. A brain pet: its brain has the body. |
| `Starting` | Taken, not done yet: the body is changing hands (a few steps, up to about 5 s while its current action ends), or Kiln asks again for what was refused just now (a full queue, the order back to follow after a fight). |
| `WaitingForBody` | No player is near the body: an order that takes another lease waits, and a Follow or an Attack already under way moves nothing. A Stay that holds the pet is `CarriedOut`. |
| `WaitingUnderRide` | A rider holds the body; the order comes after the ride. |
| `Unknown` | Only a client's view from a server before 0.2.0-dev.33.28, which does not say. |

For mod authors: **treat a value you don't know as waiting** (the enum may grow). `Pets.Command` answers with the state
in `PetResult.Pet`; `PetOrderStateChangedEvent` tells every later change on a live pet (a summon, a dismiss or a down is
told by its own events, whose `Before` and `After` carry it). `CarriedOut` is about who holds the body, not how well a
follow gets along: no route, an owner in the air or a pet left far behind without catch-up are not waits.

```csharp
Events.On<PetOrderStateChangedEvent>(e =>
{
    if (e.Change.After.OrderState == PetOrderState.CarriedOut) Log.Info($"{e.Change.After.DisplayName} does what it was told");
});
```

A change of the state alone counts as one of the pet's state (`StateRevision`), but saves nothing: it dirties no save, a
durable pet stays durable, and a request made at the revision before it is not `StaleRevision`. The test kit makes the
two waits: `kiln.Pets.SetAsleep(pet)` and `kiln.Pets.SetRidden(pet)`.

Following (QueryInput): walk-only routes from kiln.queries (Found, reaching the target, every point a walk; never code 0
with no points, never partial), at most 4 requests in flight, a new route past 2 m of owner movement or each
`RepathInterval` (JSON `repathSeconds`). An answer comes some steps later: the pet goes on from the piece of the route it has
got to meanwhile (no farther along than it walked, not on another floor), not back to the route's start. When it is on no
piece of it, or past its end, it walks to that start or end only if that is nearer the owner; else it goes on along the route
it has and asks again, the next time it stands and asks, and a third answer is taken as it is. Input is written only while the broker's `can_drive` says so. **Path clearance is measured, not guessed**
(19d §4.3a, gate C6): the HorizontalSpace/VerticalSpace a route asks for come from an accepted profile per creature and
scale, measured on the body it still has ([below](#measured-clearance-gate-c6)); without one the pet does not walk routes
and only catches up (`ClearanceMappingUnverified`). Catch-up puts the body on validated ground next to the owner (ground under its centre and
4 footprint points, a floor spread of at most 0.5 m, a clear column, no entity origin within 2.5 m but the owner's and
the pet's own, or, where every spot has one, none within 1.25 m: a stone or a fallen branch is an entity too; the same check places a summoned body, an anchor and a revived body), and only with the broker's
authority, then checks that it settled (within 1 m after 0.5 s); one that does not settle stops and waits 10 s before
another checked try. A search that finds no ground, a refused teleport and a refused route wait 1 s before the next one
(a route sooner when an owner on the ground walks on), a path request kiln.queries did not take waits 0.25 s, and a catch-up that settled starts the time without a route afresh. **No catch-up while the owner is in the
air** (gliding, falling or flying, also on a ride seat whose body is; the rule guards and villager follows go by), in any
movement mode: the pet waits on the ground (a brain's or the guard's walk goes on), the time without a route stands still,
and the first step after the landing catches up a pet that is still too far. The state alone is not believed for ever: an
owner who stays within 2 m for 3 s (creative flight standing still, a seat), or "falls" for 3 s without 2 m of height
lost or gained (a body seated on something that drives), is caught up to where there is ground, once per place. Stay holds
with zero input. EngineGuard sends the game's own guard event (Kiln.Creatures' keeper is not run beside it). Attack hands
the body to the game's AI under PetCombat with the target preferred; a target that is gone or dead puts the pet back on
follow, as does one that is protected when the attack starts.

**A creature block's own brain** (`PetMovementMode.Brain`, since PETS-2): a pet on a creature block whose behaviour names
an `NpcBrain` keeps that brain. The definition is refused (`CreatureUnsupported`; a block's `movement.mode` error) for a
game creature or a block without a brain. Kiln makes, guards and retires the body as for every pet and holds its base
lease, `PetFollow` (the game's AI off, the SteeringAgent removed); once the body is live, Kiln.Blocks starts the brain
under that lease (its `MoveTo`, `Face`, `Pose` write only while the lease drives the body: a rider preempts it like any
pet). The brain reads `NpcControl.Pet` (owner, order, target, state) and `NpcControl.PetOwner` (the owner's player entity)
and decides what Follow, Stay and Attack mean for it; an order moves no lease (no PetCombat: the brain fights with its
own attacks, and the native hit rule decides every hit as for any pet). Kiln writes no input of its own; it only puts a
far pet (beyond `CatchUpDistance`) next to its owner when `AllowCatchUp`, never while it stays, and ends an attack whose
target is gone. Retirement stops the brain first (its `Stop` runs, then it writes nothing). Kiln.Blocks never takes a
pet's body over on its own (its poll for brain creatures leaves pet bodies alone; before PETS-2 it asked the broker for a
lease of its own and was answered Busy), and a pet's body without the pet's lease is never written.

## Measured clearance (gate C6)

The space a pet's route asks kiln.queries for (`HorizontalSpace`, `VerticalSpace`) is never derived from the body's radius
or height: nothing proves what the game's two numbers mean physically. It is a **profile**, measured on a dedicated lab
server by `tools/pets-clearance` (no game client) and accepted only when the gate passes.

**The gate** (per creature, scale and game build): the lab builds fixtures of building blocks, sealed lanes whose only
walk from the start to the exit room is one measured opening: corridors 0.5, 1 and 2 m wide with 0.5, 1, 1.5, 2 and 3 m
of headroom, plus a 1.5 m gap under 3 m, the game's door-wall doorway (2 x 2.5 m), two S-bends (1 and 2 m) and a wide
open control. The creature is
spawned without an owner and held by Kiln.Pets' own broker leases; for every pair of the session's sweep (by default
`HorizontalSpace` 0, 0.5, 1 and 2 m and `VerticalSpace` 1, 1.5, 2 and 3 m) the lab asks
for a route through each fixture, and **Kiln.Pets' real follower and mover** walk every accepted route (the body's
`ActorInput` under the broker's `can_drive`), catch-up and teleport off, logging the body's position every step. All
times (traces, waits, the follower's repath and stuck timers) are game seconds from the game's own clock, never a count
of steps: a dedicated server steps its world 15 to 25 times a second (the lab's, about 22). The body's own walker (the
game's guard walk) walks each fixture too, as the comparison. `tools/pets-clearance/profiles.py` judges each walk: a
pass crosses the exit by the body's length without its movement collider meeting a wall or a ceiling closer than its
size allows, without a stall and without a teleport. A pair passes when no accepted route failed or stayed unknown and
the control passed. A passing pair vouches for the body only where the fixtures measured it: a passage in the world is
a whole number of 0.5 m cells, so a gap or headroom one cell narrower or lower than the body that lies between the
widest/highest the pair refused and the narrowest/lowest it was walked through, unmeasured, is one the pair might take
and the body cannot walk. The profile is the passing, vouching pair that walks the most fixtures; on a tie, the larger
vertical and then the larger horizontal requirement, which refuses more of what the fixtures did not measure. A body
wider than the widest measured gap (2 m) or taller than the highest measured headroom (3 m) gets no profile: every pair
it passes walks only the control, which says nothing about the gaps in between. Nor does a body whose walker and
collider Kiln.Pets could not read in the lab.

**Body profiles.** The routes kiln.queries finds do not depend on the creature (the lab's route sweeps were identical
for every creature it calibrated), and the walk is the movement collider's: every body stalled exactly its collider's
radius before an opening it could not pass, and Spider Mama's 2 m collider kept exactly 1 m from both walls of a 2 m
corridor. So creatures with the same body (path walker radius and height, movement collider width and height, the
template's own scale) walk the same. When three or more walking creatures with one body were calibrated at a scale on a
build, `profiles.py` also writes a **body profile** (`"match": "body"`) with the best pair that passes and vouches for
every one of them (ranked as a creature's pairs are, by the fewest fixtures any of them walked with it; when they all
chose the same pair, that pair), and Kiln.Pets applies it to every walking creature with that body (its template finds
paths and has no flying component). One creature of the body without a profile, or no pair that every one of them
passes, and the body gets none. Within one source a creature profile wins over a body profile ("Where profiles come
from", below).

**What the lab measured** (game build 1287369; five sessions, 25 creature-and-scale runs; PETS-4's six more on the low
course are [below](#low-ceilings-and-narrow-gaps-pets-4)):
- `VerticalSpace` acts as the headroom a route needs. A route is found only where the ceiling is at least that many
  metres up: under 0.5 m none of 1 to 3; under 1 m only 1; under 1.5 m, 1 and 1.5; under 2 m and the 2.5 m door, up to
  2; under 3 m, all of them.
- `HorizontalSpace` 0.5 finds routes through 1.5 m and 2 m gaps (the corridors, the door, the 2 m S-bend) and never
  through 1 m or 0.5 m ones. 1 and 2 find only the 5 m control. 0 (PETS-4) finds the straight 1 m gaps too, but never a
  0.5 m gap and never the 1 m S-bend's two corners.
- The routes are the same whatever the creature: every creature's sweep gave the same answer for every fixture and pair.
- The walk is the movement collider's. A body that cannot pass stalls exactly its collider's radius short: 0.5 m for a
  1 m collider, 0.375 m for the rat's 0.75 m, 1 m for a 2 m one under a 1 m ceiling, and 0.66 m before a 1.5 m gap for
  a 2 m one (where a 1 m radius meets the opening's edges). The model does not count: the Shroud Stalker's 4 m model on
  a 1 x 2 collider walks exactly as the Vukah. Nor does the pet's scale: at scale 1.5 the collider stays as it was.
- No calibrated enemy body passes under a 1 m ceiling, whatever its collider's height (the rat's is 0.75 m), though
  `VerticalSpace` 1 accepts that route (the shortest wildlife and farm bodies do:
  [below](#low-ceilings-and-narrow-gaps-pets-4)). Every one up to 1.5 m tall walks under 1.5 m (PETS-4), so its pair
  has `VerticalSpace` 1.5. The 2.5 m bodies also stall under 2 m, so their pair has 3. The 2 m wide bodies stall in the
  1.5 m gap that 0.5 takes, so they walk open ground only (2/3).
- The body's own walker (path walker radius 0, height 2) also gets through the 1 m gaps that 0.5 refuses. Since PETS-4
  the 1 m wide bodies walk them too (`HorizontalSpace` 0): through the middle, their collider meeting both walls.
- At scale 1.5 the gate judges the body as a player sees it (a 0.75 m radius), and the bodies keep 0.63 to 0.64 m from
  the 2 m S-bend's corner, at the edge of the 0.65 m the check allows: the hound, the boar and the wolf came out at three
  different pairs (0.5/2, 0.5/3, 2/3). Each keeps its own, and the body profile at 1.5 is the best pair all three pass,
  2/3 (open ground).

**Kiln's shipped profiles** (game build 1287369, scale 1). Body profiles, for every walking creature with the body:

| Movement collider (width x height, m; walker 0/2, template scale 1) | Creatures calibrated | Walking templates with the body | HorizontalSpace / VerticalSpace |
|---|---|---|---|
| 1 x 2 (the most common: humanoids, constructs, the Fell and Scavenger enemies) | Vukah, Drak'Dal Chieftain, Fell Scout, Shroud Stalker | 300 | 0 / 2 |
| 1 x 1 (the beasts) | early-game wolf, Wolf, Boar, Sabertooth, Scavenger Hound, Hollow Hound, Spider | 31 | 0 / 1.5 |
| 1 x 2.5 | Vukah Bonebreaker and the two other Bonebreaker templates | 3 | 0 / 3 |
| 2 x 2 | Spider Mama, Vukah Bonehunter, Drak'Dal Hunter | 8 | 2 / 3 (open ground) |
| 1 x 1 at scale 1.5 | the Scavenger Hound, the Boar and the early-game wolf at 1.5 (each keeps its own) | 31 | 2 / 3 (open ground) |

Creature profiles (each calibrated on its own; among Kiln's, a creature profile wins over a body profile):

| Creature | Movement collider (m) | HorizontalSpace / VerticalSpace |
|---|---|---|
| `game:enemy_vukah_melee` (Vukah), `game:enemy_lizardpeopledrak03_elite_melee` (Drak'Dal Chieftain), `game:enemy_fogger_soldier01` (Fell Scout), `game:enemy_fog_predator` (Shroud Stalker) | 1 x 2 | 0 / 2 |
| `game:enemy_vukah_melee_elite_armored` (Vukah Bonebreaker), `game:enemy_vukah_melee_elite_unarmored_wip`, `game:base_enemy_vukah_melee_elite_hookpte` | 1 x 2.5 | 0 / 3 |
| `game:enemy_wildbeast_wolf_earlygame`, `game:enemy_wildbeast_wolf_hook_ag2` (Wolf), `game:enemy_wildbeast_boar` (Boar), `game:enemy_wildbeast_sabertooth` (Sabertooth), `game:enemy_scavenger_hound` (Scavenger Hound), `game:enemy_skeleton_hound` (Hollow Hound), `game:enemy_wildbeast_spiderant_melee` (Spider) | 1 x 1 | 0 / 1.5 |
| `game:enemy_fogger_wildbeast_infestedboar` (Fell Boar) | 1 x 1.5 | 0 / 1.5 |
| `game:enemy_wildbeast_rat_hook` (Rat), `game:enemy_wildbeast_rat_coldheights_variation_hook` | 0.75 x 0.75 | 0 / 1.5 |
| `game:enemy_wildbeast_spiderant_huge_hookpte` (Spider Mama), `game:enemy_vukah_ranger_elite_hive_tyrant` (Vukah Bonehunter), `game:enemy_lizardpeopledrak02_ranger` (Drak'Dal Hunter) | 2 x 2 | 2 / 3 (open ground) |
| `game:enemy_scavenger_hound`, scale 1.5 | 1 x 1 | 0.5 / 2 |
| `game:enemy_wildbeast_boar`, scale 1.5 | 1 x 1 | 0.5 / 3 |
| `game:enemy_wildbeast_wolf_earlygame`, scale 1.5 | 1 x 1 | 2 / 3 (open ground) |

Of the game's 389 walking enemy templates (no bosses), 345 have a profile at scale 1: 342 through a body profile, plus
the two rats and the Fell Boar (bodies with too few creatures for a body profile). The other 44 catch up: 11 bodies wider
than 2 m (the Fell Critter Queens' 4 x 3, four 3.5 m wide ones), 21 tentacles, wisps and Shroud Flayers with 0.1 m
colliders, 10 templates with a scale of their own (1.3, 0.8, 1.2, 0.4, 1.4, 3) and two unfinished yak templates (walker
radius 1). At scale 1.5 the three creature profiles above and the 1 x 1 body profile apply; at any other scale none.

### Wildlife and farm bodies (PETS-3)

The same gate, run over the game's wildlife and farm creatures (the creatures registry's 82 wildlife and 11 farm
templates, `kind` wildlife and animal; the 40 with both a Wildlife and an Animal component are the tameable animals): 30
creatures in five lab sessions on game build 1287369, scale 1 (out/pets-3). Two things differ from an enemy: they have
no enemy AI, so there is no guard walk of their own to compare with (the lab skips it), and the game's peaceful ones
(the dogs, the cats, the babies) have no Health component, which changes nothing in the walk.

What the lab measured:
- The routes are the enemies' routes: every wildlife and farm creature's sweep gave the same answer for every fixture
  and pair as every enemy's before.
- Every wildlife and farm body walks on Kiln's follower under the PetFollow lease (its SteeringAgent, through which its
  wildlife program steers, removed): every accepted route through a 1.5 m or 2 m gap, the door and the 2 m S-bend was
  walked to the exit.
- Their bodies are small: 0.3 to 1 m wide and 0.7 to 1.6 m tall (the yak's walker has a 1 m radius). None is wider than
  the 1.5 m gap, so none stalls where `HorizontalSpace` 0.5 takes it.
- The bodies taller than 1 m stall under the 1 m ceiling that `VerticalSpace` 1 takes, so 0.5/1 fails the gate for them.
  Those 1 m tall or less (the cats, the bunnies, the farm babies of 1 m and the 0.7 m bunny baby, and the 1 x 1 farm
  sand digger baby, where the seven 1 x 1 enemy beasts and the enemy rat stalled) walk under it, but no fixture measured
  a ceiling lower than 1 m, where `VerticalSpace` 1 might take a route they cannot walk, so 0.5/1 did not vouch for
  them either, and every one got 0.5/2. PETS-4 added that ceiling and measured them again
  ([below](#low-ceilings-and-narrow-gaps-pets-4)).
- One creature never stood at a fixture's start: `game:enemy_wildlife_bunny_sm` (a 1 x 2 body) fell through the lab's
  floor and never grounded, so the lab measured nothing of it. `profiles.py` reports such a body as not calibrated, as
  any body the lab asked no route for (its PetFollow lease never got ready, or the session ended after its body line):
  it gets no profile, neither makes nor blocks a body profile, and in a `--merge` run leaves the merged file's profiles
  as they were. A body that stood at some fixtures' starts and not at others is calibrated, and inconclusive at those
  for every pair (no profile of its own, so it blocks its body's profile). The 1 x 2 body profile still applies to
  `game:enemy_wildlife_bunny_sm` (it is its body); whether that creature walks is not known.

Kiln's shipped profiles for them (game build 1287369, scale 1; the pairs PETS-4 measured). Body profiles, for every
walking creature with the body (Kiln's creature profile still wins among Kiln's):

| Movement collider (width x height, m; walker 0/2, template scale 1) | Creatures calibrated | Templates with the body | HorizontalSpace / VerticalSpace |
|---|---|---|---|
| 0.4 x 1.2 (the dogs) | `game:animal_wildlife_dog_05_white_ag2`, `_dog_01_bright_ag2`, `_dog_03_dark_ag2` | 10: the five wild dogs and their five placement helpers | 0 / 1.5 |
| 0.35 x 0.8 (the cats) | `game:animal_wildlife_cat_01_black_ag2`, `_cat_02_striped_ag2`, `_cat_03_bright_ag2` | 6: the three cats and their placement helpers | 0 / 1 |
| 0.3 x 1.4 (the goats, the capybara) | `game:animal_wildlife_t1_goat_ag2`, `_t5_goat_coldheights_variation_mountaingoat`, `_t6_capybara_ag2` | 6: the three and their farm placement helpers | 0 / 1.5 |
| 0.3 x 1 (the bunnies) | `game:animal_wildlife_t2_bunny_ag2`, `game:base_animal_wildlife_t2_bunny_ag2`, `game:placement_helper_t2_animal_farm_bunny` | 3 | 0 / 1 |
| 0.5 x 1.5 (the turkey, the desert bird) | `game:animal_wildlife_t3_bird_turkey_ag2`, `_t4_bird_desert_ag2`, `game:placement_helper_t3_animal_farm_turkey` | 4: the two and their farm placement helpers | 0 / 1.5 |
| 0.4 x 1 (farm babies) | `game:animal_baby_t1_goat`, `_t3_turkey`, `_t4_bird_desert`, `_t5_mountaingoat` | 4 | 0 / 1 |
| 1 x 1 (the enemy beasts' body profile) | the seven enemy beasts above and `game:animal_baby_t4_sanddigger` | 3 farm templates (the sand digger baby, `game:base_animal`, `game:base_animal_babies`) | 0 / 1.5 |
| 1 x 2 (the enemies' common body profile) | the four enemies above (`game:enemy_wildlife_bunny_sm` not calibrated) | 16 wildlife templates: base templates, the deprecated cat-deer, a test plant | 0 / 2 |

Creature profiles only (too few creatures of the body for a body profile):

| Creature | Movement collider (m) | HorizontalSpace / VerticalSpace |
|---|---|---|
| `game:animal_wildlife_t2_catdeer_ag2` (cat-deer), `game:placement_helper_t2_animal_farm_catdeer` | 0.5 x 1.4 | 0 / 1.5 |
| `game:animal_wildlife_t5_yak_ag2` (yak), `game:placement_helper_t5_animal_farm_yak` | 1 x 1.3 (walker radius 1) | 0 / 1.5 |
| `game:animal_wildlife_bunny_coldheights_variation` (its template's own scale 1.4) | 0.3 x 1 | 0 / 1.5 |
| `game:animal_baby_t2_bunny` | 0.3 x 0.7 | 0 / 1 |
| `game:animal_baby_t2_catdeer`, `game:animal_baby_t6_capybara` | 0.4 x 1.25, 0.3 x 1.25 | 0 / 1.5 |
| `game:animal_baby_t5_yak` | 0.3 x 1.6 | 0 / 2 |

Of the 82 wildlife templates, 50 have a profile at scale 1 (20 calibrated, 30 through a body profile), and all 11 farm
templates (9 calibrated, 2 through the 1 x 1 body profile): every wildlife and farm creature that walks on land. The
other 32 catch up:
- the 28 fish (a 0.4 x 0.4 collider on a 0.5 m walker, `Base_Animal_Wildlife_WaterOnly`): not calibrated, as a pet's
  routes are walk-only and the lab's fixtures are dry;
- the 3 flying birds (not walkers: flying pets wait for riding's flight);
- `game:animal_wildlife_sanddigger_simple_test`, a test template (1 x 1.5, the Fell Boar's body, which has only that
  creature's profile).

**The bot lab** (out/pets-3 runs r1 and r2, the same both times, with the dog's profile of then, 0.5/2): a wild dog
(`game:animal_wildlife_dog_05_white_ag2`, no Health component) tamed by the game's farm transformation, adopted and
summoned through the command path, with Kiln's shipped profile (no server file). It walked beside the bot, 2 to 3.5 m behind it, 34 m through room, 2 m gap and room
with no catch-up and no step longer than 0.08 m; then through the 2 m S-bend and the door the same way. It caught up
where it should only: when the bot went 85 m away, when the bot went into another sealed lane (no route), and when the
bot went through a 1 m corridor (`HorizontalSpace` 0.5 has no route there; one catch-up after `StuckSeconds`). Its
health read 0/0, Ready and Live throughout.

### Low ceilings and narrow gaps (PETS-4)

Owner decisions 11-28: short animals should walk under low ceilings, and narrow ones through 1 m gaps, wherever their
bodies fit. Until PETS-4 every profile had `VerticalSpace` 2 or more and `HorizontalSpace` 0.5 or more, so every pet
caught up under a ceiling below 2 m and through any gap below 1.5 m.

**The low course.** The corridors now have 0.5, 1, 1.5, 2 and 3 m of headroom at each of the 0.5, 1 and 2 m gaps. The
0.5 m ceiling is the one `VerticalSpace` 1 must refuse before it vouches for a body under 1 m: a passage half a metre
high is one cell lower than such a body. The default sweep adds `HorizontalSpace` 0 (the game's own value for most of
its bodies) and `VerticalSpace` 1.5 (`calibrate.sh --horizontal/--vertical` choose a session's pairs).

**What the lab measured** (six sessions, 46 creatures, 824 walks, game build 1287369, out/pets-4):
- The routes again were the same for every creature. `HorizontalSpace` 0 finds the straight 1 m gaps, never a 0.5 m
  one, and not the 1 m S-bend (its two corners). `VerticalSpace` 1.5 finds headroom of 1.5 m or more. No pair from 1
  up finds the 0.5 m ceiling.
- Every body up to 1 m wide walks the 1 m gaps: the 0.3 to 0.5 m wildlife bodies with room to spare, and the 1 m beasts,
  humanoids and the yak straight through the middle, their collider meeting both walls (no stall, no push).
- The bodies 1 m tall or less (the cats, the bunnies, the farm babies, the 0.7 m bunny baby) walk under 1 m. Those up
  to 1.5 m walk under 1.5 m: the dogs, goats, the capybara, the turkey and desert bird, the cat-deer, the yak, the
  cold-heights bunny, the 1.25 m babies, and the 1 x 1 beasts, both rats and the Fell Boar (1.5 m under 1.5 m). The
  1.6 m yak baby stalls under 1.5 m, and the 2.5 m Bonebreakers under 2 m, as before.
- The capybara baby walks slowly: it crosses every exit by its length but is still walking when the 20 s walk ends,
  as in PETS-3.

**What changed.** 55 of the 62 shipped profiles have a smaller pair and none a larger one (`profiles.py --against`
checks the regenerated file against the shipped one: a profile that is gone or has a larger pair fails it). The other 7
are the 2 m wide bodies (open ground only) and the three scale 1.5 creatures, which were not measured again. One body
profile is new: 1 x 1 at scale 1.5 (2/3), from the body rule above.

| Bodies | HorizontalSpace / VerticalSpace | Walks beside its owner |
|---|---|---|
| cats, bunnies, farm babies, the bunny baby | 0 / 1 | through 1 m gaps, under 1 m ceilings |
| dogs, goats, capybara, turkey, desert bird, cat-deer, yak, cold-heights bunny, 1.25 m babies; the 1 x 1 beasts (wolves, boar, Sabertooth, hounds, Spider), rats, Fell Boar, sand digger baby | 0 / 1.5 | through 1 m gaps, under 1.5 m ceilings |
| the yak baby (1.6 m); the 1 x 2 humanoids (300 templates) | 0 / 2 | through 1 m gaps, under 2 m ceilings |
| the 1 x 2.5 Bonebreakers | 0 / 3 | through 1 m gaps, under 3 m ceilings |

A pet still catches up through a 0.5 m gap, around a 1 m corner, and under a ceiling lower than its pair.

**The bot lab** (out/pets-4 runs r1 and r2: the dog in both, the same both times; the cat in r2 only, as r1's scenario
missed the answer to its grant and skipped it): two small pets of a lab bot, each summoned through the
command path on Kiln's shipped profile (no server file). A cat (`game:animal_wildlife_cat_01_black_ag2`, granted, 0/1)
and the wild dog tamed by the game's farm transformation and adopted (0/1.5), both with no Health component. Per fixture
the bot was put in the sealed lane (the pet caught up into it), then walked through the passage into the exit room:

| Pet | Fixture | Walked beside the bot | Catch-ups |
|---|---|---|---|
| cat | 1 m gap under a 1 m ceiling | yes, 6.4 m, no step longer than 0.03 m | 0 |
| cat | 2 m gap under a 1 m ceiling; 1 m gap under 3 m | yes, the same | 0 |
| cat | 2 m gap under a 0.5 m ceiling; 0.5 m gap | no route: it stayed, then caught up into the exit room | 1 each |
| dog | 1 m gap under 3 m; 2 m gap under a 1.5 m ceiling | yes, 7.6 m, no step longer than 0.075 m | 0 |
| dog | 2 m gap under a 1 m ceiling; 0.5 m gap | no route: it stayed, then caught up into the exit room | 1 each |

Both read health 0/0, Ready and Live throughout, and their Dismiss answered Ok.

**Where profiles come from**: three sources, in this order. **Any profile of an earlier source beats any profile of a
later one**, and within one source a creature profile beats a body profile (owner decisions 11-27), among the profiles of
the running game build ([other builds' profiles](#profiles-of-another-game-build)):

1. the operator's creature profile;
2. the operator's body profile;
3. the defining mod's creature profile;
4. the mod's body profile;
5. Kiln's creature profile;
6. Kiln's body profile.

| Source | Applies to |
|---|---|
| `kiln/data/kiln.pets/clearance.json` | every pet on this server (an operator's file, a calibration run's output) |
| `<mod folder>/pets/clearance.json` | the pets that mod defines (its own creature block, or a game creature at its scale) |
| Kiln's shipped profiles (`clearance.json` inside `Kiln.Pets.dll`) | every pet |

So an operator overrides a mod's profiles for that mod's pets by writing a profile for the same creature, or for its
body, at that scale and game build into the server's file: an operator's body profile beats the mod's creature profile
too. kiln.log notes it once per creature and scale ("the server's clearance body profile for ... overrides mod ...'s
creature profile"). To undo the override, remove that entry (or the file): the mod's own profile applies again within
10 s (the files are read again then). In the same way a mod's body profile beats Kiln's creature profile for the mod's
pets. Every candidate is still checked against the body; a body profile is for walking bodies only, so for a body that
does not walk the next creature profile down answers.

### Profiles of another game build

A game update does not throw the measurements away. Kiln takes a profile of the running build first, in the order above.
Only when none of them fits, or there is none, it goes through the profiles of other builds the same way: source by source,
within a source the newest build first, and of one build the creature profile before the body profile. The body and walker
checks are the same, so a creature whose body the update changed has no profile until a new calibration. The same applies
when Kiln does not know the running build (no build record); while the build is still being identified, the pet waits.
kiln.log says once per creature and scale which build the measurement is from and which one runs.

**Format 1:**
```json
{ "format": 1, "profiles": [ {
  "creature": "game:enemy_vukah_melee", "scale": 1, "game": 1287369,
  "horizontalSpace": 0.5, "verticalSpace": 2,
  "body": { "walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 2, "templateScale": 1 },
  "calibration": { "lab": "dev32-pets-clearance", "date": "2026-11-27", "gate": "19d C6",
                   "passed": ["corner-w2", "..."], "refused": ["corridor-w1-h3", "..."],
                   "pairs": { "0.5/1": "accepted a route the body cannot walk: ...", "0.5/2": "pass" } } },
  { "match": "body", "scale": 1, "game": 1287369, "horizontalSpace": 0.5, "verticalSpace": 2,
    "body": { "walkerRadius": 0, "walkerHeight": 2, "colliderWidth": 1, "colliderHeight": 1, "templateScale": 1 },
    "calibration": { "gate": "19d C6, by body", "creatures": ["game:enemy_wildbeast_boar", "..."] } } ] }
```
- `creature` is the Kiln id, `scale` the definition's `Level.Scale` (a number, 0.25..4; none is 1, text is no scale). A
  game creature's id matches whatever its case, as the creatures registry resolves it; a creature block's id matches
  exactly. A body profile has `"match": "body"` and no `creature`.
- `game` is the game's own build number (svn), shared by a dedicated server and a hosting client. Kiln uses the record
  for the running executable and side under `sigdb/builds/<side>/<sha256>.json` in the active build pack, or in
  `kiln/` when no pack is active. It decides which profile is taken first, not whether one counts
  ([above](#profiles-of-another-game-build)).
- `body` is the creature's template as it was measured: the path walker's `horizontalRadius`/`height`, the movement
  collider's `width`/`height` (unscaled) and `templateScale`, the template's own `ScaleComponent.uniformScale` (a
  creature block's `Body.Scale`; default 1, a body profile states it). A body that differs now (a game update, a creature
  block that changed its `Body.Size` or `Body.Scale`, a data pack) invalidates the profile; Kiln reads a template's body
  again every 10 s.
- `calibration` is the evidence summary; Kiln does not read it.
- A profile without `game` or `body`, out of range, or with a `scale` that is not a number, is left out with a warning
  naming it; a file of another format, or the pre-dev.32 bare list, gives none. A file Kiln cannot read (another
  program holds it open, its permissions) gives none while it cannot: kiln.log warns once, and Kiln tries it again
  every 10 s, also when its last write time stays the same (fixed permissions).

**Refusals** (the follower's `Limited`, always `ClearanceMappingUnverified: ...`): no measured path clearance for the
creature at the scale; no profile names it and no body profile is its body (or its template does not walk); the body
changed since it was measured; the body cannot be read here; the build is still being identified (the first moment after
start).

Mods can read the server world's measured profiles in `kiln:clearance`. Each row gives the build it was measured on (not
always the running one), scale, both spaces and
source (`server`, `mod`, `kiln`) for a creature and scale or a body hash. Forced profiles from tests or the calibration lab
stay out. Where definitions share a key the highest-priority source supplies the row, with ties settled by definition id.
The `kiln:itemCosts` snapshot gives the item and count for each enabled, resolved revive cost under `<mod>:<pet>.revive`.
Kiln.Pets refreshes both [declared registries](../modding/registries/declared.md) on the tick after definitions change
and checks again every 10 s.

## The native safety module (kiln.pets v1)

Native, in the pinned broker DLL, POD records, no managed code on a worker:

- **Death policy** (kiln.decisions' native death guard, installed with the first row): a guarded body is never marked
  dead; its health reaching 0 latches DownPending (after the broker's quarantine) and Kiln.Pets retires it at the next
  Pre; a staging body is skipped without a down.
- **Hit policy** (asked by kiln.combat before ApplyHit, before every other policy, for every hit a pet row is part of):
  one rule for damage, reaction, knockback and aggro, the pet's declared rule. Pet to player, player to pet, pet to
  another owner's pet: denied unless both sides are by-mod-rule and the owners a declared pair. Pet to a creature: harm
  only to an unowned enemy-AI creature of a declared hostile faction (a player-like component always protects). Creature
  to pet: harm only from such a creature. Unknown source, terrain, buildings, anything kiln.combat could not read:
  denied. Heals: of the owner and the owner's pets only. An allowed lethal hit latches and is denied before the original
  (no death, reaction or aggro). Staging, down-pending and protection-lost rows: every hit denied.
- **Two-phase protection loss:** when decisions.native_guards goes off (or `withdraw`), every row is marked
  ProtectionLost at once and stays guarded; Kiln.Pets retires each body at the next Pre; rows go only with their bodies.
  No new body is admitted after that, also when none was bound at the moment, nor in a later world of the process.
- Ceilings: 256 rows, 256 hostile pairs; a full table refuses before anything is made.

Table: `bind`, `activate`, `inspect_body`, `collect_dirty`, `retire_binding`, `death_policy`, `hit_policy`, `involved`,
`set_owner_entity`, `set_hostile`, `withdraw` (records 96/80/56 bytes, pack 8; the header documents every field); the
Gate's petState: `state_publish`, `state_noted` (dev.32), `state_take`, `state_answer` (1.0, below).
`bind` with `KILN_PET_BIND_LOOSE` (since 0.2.0-dev.33.28) drops the row of a body that stays in the world as nobody's pet;
a row that is DownPending or ProtectionLost stays.

petState's rows (what Kiln.Pets and Kiln.Taming publish, and the held taming refunds, `taming.heldRefunds`) are one
server world's: a host that leaves its world and hosts another, or the same one again, starts them anew, and the new
world's held refunds come only from its own save. A late call of the world that ended (a thread that read the session
just before the next world began) neither reads nor changes the next world's rows: its reads find nothing, its write is
refused `gate:no_key: the server world this write was for has ended`, its Gate request `gate:no_world: the server world
this request was for has ended`, and what it publishes goes nowhere. A removed mod's revert (`GateRemoval.Revert`) of `taming.heldRefunds`
takes back that mod's own list ops, found by mod name (also after a hot reload) and element by element: what other mods
changed stays, and an element the mod took that another mod's list holds again is there once. A list is under 64 KiB of
JSON (the Gate reads and saves 65,535 bytes at most): a write of a longer list is refused, and a removal whose put-back
would be longer is kept (`kept: gate:range`). kiln.pets keeps those list ops for at most 65,536 elements of one list
(memory; Kiln.Taming alone keeps at most its saved and current lists). A write past that still goes to the list, so a
mod that keeps rewriting a list never leaves Kiln.Taming's newest held refunds unsaved: kiln.log names that mod and the
list once (`kiln.pets: petState: <mod>'s write of petState[pet:<key>].taming.heldRefunds goes to the list, ...`), and
what the write changed past those 65,536 stays at that mod's removal (what it changed before is still taken back).
Since 1.0 kiln.pets also keeps, per key, the held refunds the world's load handed back, for the rest of that world
session. A Kiln.Taming write that the Gate applies in the load's turn replaces the whole list, so Kiln.Taming reads that
copy as well ([taming.md](taming.md)). The copy is Kiln-internal (`kiln.internal.pets.state`), never a Gate key.

## The owner's view and the bar

The server sends each owner in game their own pets' full snapshot on the channel `kiln:pets` v1 (never anyone else's,
never to all): at most 5 per second while something changed, one a second as a keepalive; at most 64 KiB, 128 pets,
384 bytes an entry, names 64 bytes, definition ids 128 bytes; a fresh random session token per join and a strictly
increasing sequence. Each entry's name is the pet's `DisplayName` as the server made it (`PetViewEntry.Label` carries
it, and its `DisplayNameSource` rides in bits 5-6 of the entry's flags, bits a reader before them ignores; a view from
a server before dev.32's final release, which labelled a pet whose definition has no name with its definition id, shows
the name made from the definition id instead). The client takes only the current session's increasing sequences (a
delayed packet of an old connection never wins), goes Stale after 3 s without one (the bar hides), and clears on disconnect.

```csharp
[ClientOnly] public static class PetsClient {
    PetOwnerView? Snapshot { get; }   // pets.hud.client; one immutable snapshot
    PetViewState State { get; }       // Disconnected, Current, Stale
    PetHudOptions Options { get; }
    void Configure(PetHudOptions options);   // pets.hud.client; this game only
}
```

`Snapshot` and `Configure` check the row they declare: while `pets.hud.client` (`Pets.HudClientCapability`) is off (a
dedicated server, a game without Kiln.Network or the renderer) they throw `KilnUnavailableException` naming it. Guard
them with `Capabilities.Is(Pets.HudClientCapability)`. `State` and `Options` read on every side.

The built-in bar: at (0.03, 0.72) of the screen, 220 x UI scale wide, rows 24 x scale, at most 6 rows (live pets first,
then anchors), the pet's `DisplayName`, health, Ready/Waiting (its order waits for its body)/Downed/Recovering and the channel's progress; recovery anchors as cyan world circles
(UI markers only). Events: `PetOwnerViewChangedEvent`, `PetViewStateChangedEvent`, `PetHudOptionsChangedEvent` (client
main thread). Disabling the bar changes nothing in the game. A vanilla client receives nothing (none is built for a game
without Kiln or without `kiln:pets`) and sees the bodies as the game's creatures.

What each pet's order is doing (`PetViewEntry.OrderState`, since 0.2.0-dev.33.28) comes as message 4 of the channel, just before the
view it belongs to (same session and sequence; 17 bytes a pet). It is a message of its own so that a game before 0.2.0-dev.33.28,
which refuses a longer view entry, ignores it and reads the view as before; an entry without it says `Unknown`.

## Commands from the owner's game

A Kiln client orders its owner's pets through the server on the same channel (since PETS-2): message 2 is one command
(62 bytes, fixed), message 3 its answer to that game alone (at most 227 bytes). A command is always an explicit action of
the player (a key, a button of a mod's HUD); rendering never sends.

```csharp
[ClientOnly] Task<PetCommandAnswer> PetsClient.Send(PetCommand command);   // pets.commands
public sealed record PetCommand(PetCommandKind Kind, PetId Pet) {          // Summon, Dismiss, Follow, Stay, Attack,
    Guid RequestId; ulong ExpectedStateRevision; EntityId Target; Guid ReviveRequest;       // Revive, CancelRevive, Release
}
public sealed record PetCommandAnswer(bool Ok, string? Reason, Guid RequestId, ulong StateRevision) { PetRefusal Refusal; }
[ServerOnly] public sealed class PetCommandRequestedEvent : CancelableEvent { PlayerRef Player; PetCommand Command; PetSnapshot? Pet; string Reason; }
```

The server takes a command only as the sending game's own player (a peer without a player in game is answered
`NotInGame`), at most 8 a second per game with a burst of 16 (`RateLimited`). It posts `PetCommandRequestedEvent`
first: a mod that cancels it refuses the command (`RefusedByMod: <its Reason>`, nothing changes). Whether players may
order their pets from their own game, and which orders, is the mods' choice; by default they may. A command no handler
cancels runs as the very request a mod makes (`Pets.Summon`, `Dismiss`, `Command`, `Revive` with the cost from the
owner's first slot that holds it whole, `CancelRevive`, `Release`), so every rule of the pet holds: only the owner's
own pets (`NotOwner`), the revision (`StaleRevision`), the target rule (`TargetProtected`), the broker's leases, the
revive's cost and channel. The request id makes a resend the same request (its first answer for 10 minutes). The
answer goes back to that game alone at the pets tick after the request settles; the client's task ends with it, or
`NoAnswer` after 10 s (a server without this), `Disconnected` or `NotSent` (no Kiln server). A malformed command is
dropped unanswered. Decide on the answer's `Refusal` (`PetRefusal.RateLimited`, `RefusedByMod`, `NoAnswer`, ...), as on
every other Pets result; its `Reason` is for logs. Lab proof with a bot player: a lab peer stands in for the bot's game (`Network.LabStandIn`,
labbot-test's `standin`), out/pets-2.

## Requests through the Gate (petState, since 1.0)

petState's five actions (`PetState.Summon`, `Dismiss`, `Command`, `Revive`, `Release` in Kiln.Gate; `petState[pet:<key>]`)
are the same requests as `Pets.Summon` ... `Pets.Release`, asked through the Gate instead of called. All five ran on a real
dedicated server with a bot player, also right after the player joined and after a restart.

A server mod can let players summon their own pets through the [multiplayer Gate](../network.md#the-gate-in-multiplayer-kilngate-and-gaterequestevent-020-dev32).

```csharp
[Subscribe]
private void OnRequest(GateRequestEvent e)
{
    if (e.Registry == "petState" && e.Kind == GateRequestKind.Action && e.Field == "summon" && e.TargetsSender)
        e.Accept();
}
```

Without `e.TargetsSender`, this handler also lets players summon another player's pet.
Kiln checks an explicit `request.pet` against the key. An unknown or ambiguous key or a tame attempt gives false.
The action runs only for the pet, owner and world the server mod answered for.

- **At the turn** kiln.pets (native) checks the call and answers it PENDING: the key names one pet (the full id
  Kiln.Pets published under it; a key two ids fold to, a tame attempt's key or a key nobody published is `gate:no_key`;
  `request.pet` names the pet outright and must fold to the key), and the optional `request` object holds only
  `requestId` (a GUID), `expectedStateRevision` (0: any), `pet`, and for `command` `order` (`follow`, `stay`, `attack`)
  and, with an attack only, `target` (`"e:<id>"`, or `"e:<id>.<serial>"` as `GateKey.Of(EntityRef)` writes it). Anything
  else is `gate:range`.
- **At its tick** Kiln.Pets takes the waiting calls (`state_take`, a JSON array) and runs each as the request a mod
  makes, for the pet's owner in game (`OwnerOffline` otherwise): the same checks (`NotOwner`, `StaleRevision`, `Busy`,
  the target rule, the revive's cost and channel; a revive pays from the owner's first slot that holds the whole cost),
  the same payload and the same request ids. A request id asked again, through the Gate or by a direct call, is the same
  request: its first answer, nothing done twice (the receipt says `"repeat": true`), also when an `"e:<id>"` target,
  captured again at each try, had no serial at one of them because kiln.world had no answer (`EntityRef`'s same-entity
  rule, 1.0); the same id for another request is `RequestConflict`, this request's own refusal (no `repeat`). Answers are kept 10 minutes, a release's too when a save
  dropped the released pet's record meanwhile; a released pet's key names no pet, so a release asked again names it in
  `request.pet`. No request id: Kiln.Pets makes a new one.
- **A new world**: Kiln.Pets takes its requests once the roster is in it (the tick after its first), so none is judged by
  the world before.
- **Its answer** comes once, when the request settles (a revive: when its channel ends): applied, or refused
  `gate:refused: <the Pets reason>`, or dropped `gate:stale_key: WorldEnded` when the world ended first (a revive whose
  cost is being taken at that moment: once the cost has settled, usually a step or so later, 600 steps at most). The receipt
  holds `requestId`, `pet`, `result` (`Ok` or the `PetRefusal` word), and of the pet's record `stateRevision`, `life`
  (`ready`, `downed`, `released`), `presence` (`absent`, `live`, `recoveryAnchor`, `retiring`), `summoned` and `order`
  (`follow`, `stay`, `attack`, as petState's field). A revive adds `costs`, each `item`, `requested`, `taken` and `state`:
  `committed`, also when the request is refused or dropped after the debit, or `uncertain` with the refusal
  `UncertainCommit` or a drop (the pet stays downed, and whether the cost was taken is not known: neither paid nor free). A
  revive that was paid and did not happen is this: not applied, with a `committed` cost. `costs` is what to give back, not a
  `CostReceipt`: the mod gives the items itself, or refunds the receipt of the `ItemCostSettledEvent`
  (`ItemCosts.Refund`, in the same world). Send a `requestId` with a revive: after the Gate gave a call up (`UNCERTAIN`, 10
  minutes), the same id asked again tells the first answer and its costs. A fault in one request refuses that one alone
  (`Failed` when it had started). Kiln.Pets
  answers through `state_answer`; kiln.pets calls no managed code.
- **Dropped by kiln.pets itself**: a call of a world that ended before Kiln.Pets took it (`gate:stale_key`), of a mod
  removed or reloaded meanwhile (`gate:revoked`), or one nobody took for 600 steps (`gate:unavailable`; new calls are
  refused while Kiln.Pets takes none). At most 65,536 calls wait (`gate:queue_full`).
- **Counted once**: a Gate request is the Gate's own action record; a direct `Pets.*` call of a mod stays a noted action
  (`state_noted`), never both.

## Capabilities

Each row's name is a public constant of `Pets` (`Capabilities.Is(Pets.SummonCapability)`; a `KilnUnavailableException`'s
`Capability` is one of them). A definition's own limits are `PetLimits`, not capabilities.

| Row | Constant | Says |
|---|---|---|
| `kiln.pets` | `Pets.ServiceCapability` | Kiln.Pets is loaded |
| `pets.definitions` | `Pets.DefinitionsCapability` | definitions register |
| `pets.records` | `Pets.RecordsCapability` | records are kept (a server world runs) |
| `pets.summon` | `Pets.SummonCapability` | bodies are made and retired (kiln.spawn, a running world, creature_control) |
| `pets.control` | `Pets.ControlCapability` | the broker takes pets' leases (creature_control) |
| `pets.follow` | `Pets.FollowCapability` | pets follow and stay |
| `pets.fight` | `Pets.FightCapability` | the native target rule and kiln.combat's seam |
| `pets.downed` | `Pets.DownedCapability` | the native death guard (decisions.native_guards) and retirement |
| `pets.hud.server` | `Pets.HudServerCapability` | owners' views are sent (Kiln.Network) |
| `pets.hud.client` | `Pets.HudClientCapability` | this game shows its owner's pets (the channel and the renderer) |
| `pets.commands` | `Pets.CommandsCapability` | owners' games order their pets through the server (the channel `kiln:pets`): a server takes them, a client sends them |

## Tests

- A mod's own tests (Kiln.TestKit): `kiln.Pets` is the real roster on the kit's world. `Join(character)` puts an owner in
  game and gives the `PlayerRef` its requests name, each step runs the roster, `Bodies` and `Of(character)` read the
  pets, `Down(pet)` lands a lethal hit, `SetAsleep(pet)` and `SetRidden(pet)` put a pet's order to wait for its body or
  under a ride, and `HostilePairs` lists the pairs `Pets.SetHostile` declared. There are no game bodies, no walking and no
  save receipts.
- Managed, offline: `managed/tests/Kiln.Pets.Tests` (definitions, the life table, receipts, the broker's leases on the
  kit's broker, following, the target rule, revive, the view and the bar; `RequestEndTests.cs`: every way a revive can end
  with what it took, a cost that never settles, a fault at every step, a logout or an unload while a body is made;
  `RequestModelTests.cs`: seeded runs of any requests, logouts, unloads, downs, saves, world ends and faults, with the rules
  that hold whatever came, also when the owners leave and come back; `KILN_PETS_MODEL_RUNS` and `KILN_PETS_MODEL_SEED` make a longer hunt); `Kiln.Blocks.Tests/PetBlockTests.cs`;
  `Kiln.Saves.Tests/ServiceCharactersTests.cs`.
- Native, host: `native/services/creature_control/tests/run.sh` (`pets_test.cpp`: rows, death and hit policies, pairs,
  withdrawal, worker reads under ASan and UBSan); `tests/test-pet-state.sh` (`pet_state_test.cpp`: petState's reads,
  the held refunds, a removed mod's revert of them (by mod name and only that mod's own list ops: after one and two hot
  reloads, with two mods and a Keep mod, an element put back once, over a saved 0.1.0 list), the 64 KiB bound at a write
  and at a put-back, a second world in the same process starting with none of the first world's rows (a late call of an
  older session clears nothing and reads, writes or publishes nothing in the newer world, a refused write leaves no row), a write past the 65,536 elements kept for removals (it
  goes, one kiln.log line per mod, what was kept before is still put back), noted requests, and
  the Gate requests' checks, take, answer and drops, under the real Gate core).
- Gate requests, managed: `PetsGateTests.cs` (`PetsGateRequestTests`: a taken request run as the owner's request, a
  repeated request id, also by a second mod, refusals, costs, the world ending, never noted; and the tick's `Serve`
  against a native table of the test's: each taken request answered once, a veto or a fault in one, requests of one pet in
  their order, a new world, a table without the requests).
- Clearance: `ClearanceTests.cs` (format 1, the sources and their order, build, scale and body checks, the template
  scale, a body read again, game ids in any case, body profiles, the follower's pair, every shipped profile, the
  wildlife and farm ones included);
  `python3 -I tools/pets-clearance/test_profiles.py` (the C6 judgement of walks, the pair chosen and whether it vouches
  for the body, the bodies the fixtures cannot judge, body profiles, a body that never stood at a fixture's start or
  was asked for no route, the profile file);
  `python3 -I tools/pets-clearance/test_calibrate.py` (`calibrate.sh run` against a lab that is not running).
- Lab (dedicated server, no client): `mods/tests/pets-clearance-lab` through `tools/pets-clearance/calibrate.sh`
  (fixtures, the route sweep, the real follower's walks, an enemy body's native walker; evidence in `runs.jsonl`). Its
  plan's `"readinessDetour": false` leaves the readiness checks to the game, for a bot lab that uses only its fixtures.
