# The mod API: pets (Kiln.Pets, dev.32+)

Part of the mod API guides ([api.md](api.md) is the index). Here: defining a pet, giving, summoning and ordering it, what
happens when it goes down, revives and their costs, who may fight whom, the owner's bar, and the rules that bite. Taming (how
a player gets a pet from a wild creature) is [api-taming.md](api-taming.md). Signatures are the common ones: grep
[api-index/Pets.md](api-index/Pets.md) (and `Blocks-pets.md` for `PetBlock`) before you write one.

**Kiln provides the framework for pet mods; your mod decides what a pet is.** Players see nothing new until they run a mod
that uses it. Kiln keeps the records (per character, in the world's save),
the bodies, the movement leases, protection, the revive channel with its cost receipts and the owner's bar. Every behaviour
choice is yours: the creature, its level, who it may fight, what going down means, what a revive costs, when to attack. Where
you say nothing, Kiln's default is the safe one: every player protected, a downed pet is a bodyless recovery anchor.

- Assembly: `Pets` in `KilnServices` (and `Blocks` for `PetBlock`). Server side. Players need Kiln for the bar only; a pet
  on a game creature shows to vanilla players as that creature. A pet on a creature block of your own needs what that block
  needs (`clients: mod`).
- Pages: `docs/kiln/modding/pets.md` (author guide), `docs/kiln/services/pets.md` (the contract), wiki
  https://frostdev.io/kiln/wiki/pets. Samples: `PetsSample` (hound and duelist, `/pet ...`), `TamingSample`.
- Status: experimental in practice. Run on dedicated lab servers and in host tests; the bar, markers, animation, attack
  orders over 30 s, anchors at login and terrain were not seen in a real game ([versions.md](versions.md)). Say so.

## Define a pet

A pet's id is `<mod id>:<name>`, lower case letters, digits, `-`, `_`, `.`. Two ways, same record:

```csharp
public override void OnLoad()
{
    // a game creature by its creatures-registry id: asks nothing of players' games
    Blocks.Define("hound", new PetBlock { Creature = "game:enemy_wildbeast_wolf_earlygame", Name = "Hound" });   // "my-mod:hound"

    // every choice spelled out, no Kiln.Blocks
    if (!Capabilities.Is(Pets.DefinitionsCapability)) return;
    var def = Pets.Define(new PetDefinition
    {
        Id = "my-mod:duelist",
        Creature = "game:enemy_vukah_melee",
        Name = "Duelist",
        Level = new PetLevelPolicy { Mode = PetLevelMode.OwnerAtSummon },
        Movement = new PetMovementPolicy { FollowDistance = 4, RunDistance = 12 },
        Targets = new PetTargetPolicy { Pvp = PetPvpMode.ByModRule },
        Downed = new PetDownedPolicy { Outcome = PetDownedOutcome.Absent },
        Revive = new PetRevivePolicy { ChannelDuration = TimeSpan.FromSeconds(5), Cost = new PetCostDefinition(Items.Lookup("Material_T1_Twigs")!.Id, 3) },
        Limits = new PetLimits { LivePerCharacter = 2 },
        Hud = new PetHudPolicy { RecoveryMarker = false },
    });
    if (!def.Ok) Log.Warn($"pet not defined: {def.Reason}");   // DefinitionInUse, CreatureUnknown, CreatureUnsupported, ...
}
```

The same as data (`blocks/*.json`, section `pets`; names are the camelCase of the C# members, durations a number of seconds
(`channelSeconds` for `ChannelDuration`); `PetsSample/blocks/pets.json`):

```json
{ "pets": { "duelist": {
    "creature": "game:enemy_vukah_melee", "name": "Duelist",
    "level": { "mode": "ownerAtSummon" },
    "movement": { "followDistance": 4, "runDistance": 12 },
    "targets": { "pvp": "byModRule", "hostileFactions": ["vukah", "fogger"] },
    "downed": { "outcome": "absent" },
    "revive": { "channelSeconds": 5, "cost": { "item": "Material_T1_Twigs", "count": 3 } },
    "limits": { "livePerCharacter": 2 }, "hud": { "recoveryMarker": false } } } }
```

| Choice | Member | Default and range |
|---|---|---|
| The body | `Creature`: a creatures-registry id (`game:enemy_...`) or a creature block of a mod (`my-mod:name`, a `CreatureBlock` handle in a `PetBlock`) | required. Never a template name or GUID. **Creatures that walk**: enemies, wildlife and farm animals (dev.32+: wildlife and farm pets follow and stay but never fight, since they have no combat AI, so an attack order is `CannotFight` and `EngineGuard` is refused); flyers, bosses and villagers are `CreatureUnsupported` |
| Name | `Name` on the block and on `PetDefinition` | the creature's own; 1 to 64 UTF-8 bytes |
| Level and size | `PetLevelPolicy`: `Mode` (`Fixed`, `OwnerAtTame`, `OwnerAtSummon`), `Level` 1..255 (not above the creature's highest), `Scale` 0.25..4 | fixed 1, scale 1 |
| Following | `PetMovementPolicy`: `Mode` (`QueryInput` Kiln's walk-only routes, `EngineGuard` the game's guard, `Brain` your creature block's own brain under Kiln's lease), `FollowDistance` 1..10, `RunDistance` up to 30, `CatchUpDistance` 10..160, `StuckAfter` 1..30 s, `RepathInterval` 0.1..5 s (TimeSpans; JSON `stuckSeconds`, `repathSeconds`), `GroundSearchMeters` 0.5..8, `AllowCatchUp` | 3 m, run past 10 m, catch up past 60 m or 5 s stuck |
| Who it fights | `PetTargetPolicy`: `HostileFactions` (never Player, AutomatedPlayer, PlayerAlly, FarmAnimal: `Define` refuses them), `Pvp` (`Off`, `ByModRule`) | Fogger, Vukah, Scavenger, WildBeast, Skeleton, Cyclops, Drak, Ancients; PvP off |
| Going down | `PetDownedPolicy.Outcome`: `RecoveryAnchor`, `Absent`, `Release`, `Body` (a decorative body lies at the anchor until it is revived; `PetSnapshot.DownedBody`); per pet in `PetDowningEvent` | a recovery anchor where it fell |
| Revive | `PetRevivePolicy` / `ReviveBlock`: `Allowed`, `ChannelDuration` 0.1..60 s, `RangeMeters` 1..8, `HealthFraction` (0, 1], `Cost` (one plain stack item, 1..999), `CancelOnMovement`, `MaxOwnerDisplacement` 0.1..2, `CancelOnObservedOwnerDamage` | allowed, 3 s, 3 m, half health, free, movement and damage cancel |
| How many | `PetLimits` (JSON `limits`): `RetainedPerCharacter` 1..128, `LivePerCharacter` 1..16, `LivePerWorld` 1..256 | 32, 1, 16 |
| The owner's HUD | `PetHudPolicy`: `Bar`, `RecoveryMarker` | both on |

A bad value throws `ArgumentException` naming the field path (in a blocks file: a `BlockError`). A revive cost's item is checked
once the game's items are readable: an item the game lacks (or gear) is your error in kiln.log, and that pet's revives are
refused `CostUnavailable` with nothing taken. `Pets.Define` of another definition under an id while one of its pets has a body
or a revive running is `DefinitionInUse`. A definition's id must start with your lower-case mod id (else `ArgumentException`).
`Was = "old-name"` on a block keeps the id through a rename: records keep their pets.

## Give, summon, order, revive, release

```csharp
if (!Capabilities.Is(Pets.RecordsCapability) || !Capabilities.Is(Pets.SummonCapability)) return;   // ask the rows you call
var key = CharacterData.KeyOf(player);                  // the character (never account-only)
var given = await Pets.Grant(key, "my-mod:hound", PetRequest.New());       // a Ready record, no body yet
if (!given.Ok) { Log.Info($"not given: {given.Refusal}"); return; }
var who = PlayerRef.Of(player);
var pet = given.Pet!.Id;
var r = await Pets.Summon(who, pet, PetRequest.New());  // a protected body 2 to 4 m away, following
if (!r.Ok) Log.Info($"not out: {r.Refusal}");           // every request answers a PetResult: check it
if (Capabilities.Is(Pets.FollowCapability))
{
    r = await Pets.Command(who, pet, PetOrder.Stay, EntityRef.None, PetRequest.New());
    r = await Pets.Command(who, pet, PetOrder.Attack, EntityRef.Of(enemy), PetRequest.New());   // your rule says when; Kiln checks the target
    if (r.Refusal == PetRefusal.TargetProtected) Log.Info("its rule protects that target");
}
if (Capabilities.Is(Pets.DownedCapability))
{
    r = await Pets.Revive(who, pet, PetRequest.New());  // stand at its recovery anchor; summon the anchor first
    if (!r.Ok) Log.Info($"no revive: {r.Refusal}");
}
r = await Pets.Release(who, pet, PetRequest.New());     // for good: a tombstone until a save holds it
if (!r.Ok) Log.Info($"not released: {r.Refusal}");
foreach (var p in Pets.Of(key)) Log.Info($"{p.DisplayName}: {p.Life} {p.Presence} {p.Health}/{p.HealthMax}");   // never empty, never an id
```

- **Server, tick thread** (`Pets.Define` is made in `OnLoad`; `Definition` and `Definitions` read from any thread). Every
  request returns `Task<PetResult>`: `await` it from a handler or command. A handler's own request runs at the next step.
- **`PetRequest.New()`** makes a fresh request id. The same id again gives the first answer back for 10 minutes (a retry never
  does it twice, also with an entity captured again: since 1.0 a ref without a serial, while kiln.world had no answer,
  and one with its incarnation are the same entity there); the same id for another request is `RequestConflict`; a nonzero `ExpectedStateRevision` that moved on is
  `StaleRevision`. `PetResult` has `Ok`, `Reason`, `Refusal`, `Pet` (after it), `Costs` (receipts), `RequestId`.
- **Refusals are results, not exceptions:** decide by `r.Refusal == PetRefusal.Capacity` (`PetRefusal`; `Reason` is text for
  logs): `Busy`, `NotOwner`, `OwnerOffline`, `AlreadyReleased`, `Capacity`, `NoSafeGround`,
  `BodyNotReady`, `ControlRefused`, `ProtectionUnavailable`, `TargetProtected`, `RecoveryNotSummoned`, `OutOfRange`,
  `CostUnavailable`, `RefusedByMod` (a mod's handler), `UncertainCommit`, ... A bad argument throws `ArgumentException`; an off row throws
  `KilnUnavailableException` naming it. A refusal after a cost was taken carries its receipts: Kiln invents no refund.
- **Rows** (ask first, [api-contract.md](api-contract.md); each is a constant, `Pets.SummonCapability` and so on): `pets.definitions`, `pets.records` (Grant, Of, Release), `pets.summon`
  (Summon, Dismiss), `pets.follow` (Command), `pets.fight` (Attack, `SetHostile`), `pets.downed` (Revive), `pets.control`,
  `pets.hud.server`, `pets.hud.client`. `Capabilities.Why(row)` says why one is off (a joined client has no server rows).

- **dev.33.28+:** `Pets.SummonInto(who, pet, creature, PetRequest.New())` makes a creature that is in the world the pet's
  body; `Pets.SetFree(who, pet, ...)` leaves the body there as a creature of no player; `Pets.SetMaxHealth(who, pet, 450, ...)`
  (`null`: the creature's own again); `PetOrderStateChangedEvent` tells of order changes. Since 33.23 `LivePerCharacter`
  also counts a pet being revived, so the second of two revives at once answers `Capacity`.

## What a pet is, over time

`PetLife` (`Ready`, `Downed`, `Released`) and `PetPresence` (`Absent`, `Live`, `RecoveryAnchor`, `Retiring`) are two axes;
`PetTransition` (`Spawning`, `Downing`, `Dismissing`, `Reviving`, `Releasing`) says what is happening: requests meanwhile are
`Busy`. `WantsSummoned` is the owner's wish: set by Summon, cleared by Dismiss, kept through logout (the next login brings the
pet back; a downed one comes back as its anchor, never its health). Saved: id, definition, life, wish, order (an attack
order is saved as follow), level, health share, anchor. Never saved: bodies, leases, targets. A record whose definition is not
defined this session stays dormant, never erased.

## Decide per pet: events

All on the server tick thread, after the change settled. Subscribe to `PetChangeEvent` for every change.

```csharp
Events.On<PetDowningEvent>(e =>                         // a down is coming: choose what it becomes (it cannot be refused)
{
    if (e.Pet.Definition == "my-mod:hound" && FarFromOwner(e.Pet)) e.Outcome = PetDownedOutcome.Release;
});
Events.On<PetRevivingEvent>(e => { if (OnCooldown(e.Owner)) e.Cancel(); });    // nothing was taken yet
Events.On<PetRevivedEvent>(e => Log.Info($"{e.Change.After.DisplayName} is back"));
```

`PetDownedEvent` comes only after the combat body is gone. `PetRevivingEvent` has the quoted `Cost` (null: free) and the
`RequestId` (`Pets.CancelRevive` names it). Also `PetGrantedEvent`, `PetSummonedEvent`, `PetDismissedEvent`,
`PetCommandChangedEvent`, `PetRecoveryAnchorChangedEvent`, `PetBodyRetiredEvent`, `PetBodyLostEvent`, `PetReviveStartedEvent`,
`PetReviveCanceledEvent`, `PetReleasedEvent`, `PetStatsChangedEvent`, `PetProtectionLostEvent`, `PetRecordCommittedEvent`
(`DurableRevision` moved: a save holds it), `PetControlChangedEvent`, `PetDefinitionChangedEvent`.

**Revive** is quoted first (a read: nothing moves), then the owner channels in simulation time next to the recovery anchor.
Leaving range, the owner leaving or going down always cancel; moving past `MaxOwnerDisplacement` and being hurt cancel when
the definition says so. At the end everything is checked again, the cost is taken exactly once from one slot of the owner's
(`ItemCosts`, [api-items.md](api-items.md#exact-costs-and-receipts-dev32)), then the pet is Ready and Live. A cost split over
two stacks is not taken. An uncertain receipt answers `UncertainCommit` and the pet stays Downed.

## PvP, defend and assist: your rule

`Pets.SetHostile(a, b, true)` declares two **characters** hostile; pets whose `Targets.Pvp` is `ByModRule` may then fight the
other character and that character's by-rule pets. Declare it when both players agreed; end it with `false`. Pairs last for the
world session. Kiln never attacks by itself: order an attack when your rule says so (the owner was hit, a key was pressed);
Kiln refuses a target the pet's rule protects (`TargetProtected`). One rule decides hits, knockback, aggro and orders.

## Walking beside the owner: measured clearance

A pet walks routes beside its owner only where Kiln has a **measured clearance profile** for its creature's body, at its
scale. Without one it still follows by catching up to its owner on safe ground (`ClearanceMappingUnverified` in
kiln.log). Kiln ships profiles for the creatures it calibrated and for bodies shared by three or more calibrated creatures
(most walking enemies at scale 1). A profile of an older game build still counts while the body is the same (kiln.log says
so once per creature); before Kiln dev.33.27 a game update left every pet catching up. A
creature block of your own, or a game creature at another scale, needs a profile of your own, made in a lab with
`tools/pets-clearance/calibrate.sh` (a Kiln source checkout on Linux and a lab base): `docs/kiln/modding/pets.md`. A body
wider than 2 m or taller than 3 m gets none.

## Adopt a creature, and orders from the owner's game (dev.32+)

- `Pets.Adopt(owner, definition, creature, PetRequest.New(), new PetAdoptOptions { ... })` makes a record over a creature in
  the world: a wild or farm animal the player tamed the game's way (`NativeTamedEvent`, with `TamedBy`), or any creature you
  give. `KeepHealth`, `RemoveSource` (its own body goes; the pet's body is Kiln's) and `Summon` are yours. Refusals:
  `SourceGone`, `NotACreature`, `AlreadyAPet`, `SourceDead`, `CreatureMismatch`, ...; a refusal changes nothing.
- A Kiln client orders its owner's pets with `PetsClient.Send(new PetCommand(PetCommandKind.Stay, pet))` (an explicit player
  action, never a frame); the server runs it as the owner's own request with every rule of the pet and answers that game
  alone (`PetCommandAnswer`: decide on `Refusal`: `RateLimited`, `RefusedByMod`, `NoAnswer`, ...). To refuse some orders,
  cancel `PetCommandRequestedEvent` on the server. Capability `Pets.CommandsCapability` (`pets.commands`).

## The owner's HUD

Kiln draws a pet bar for owners whose game runs Kiln: `PetHudPolicy` per definition, `PetsClient.Configure(new
PetHudOptions(Enabled: false))` per player. To draw your own, read `PetsClient.Snapshot` (a `PetOwnerView`, at most 128
entries) **once per frame** in a `RenderFrameEvent` handler and never act on the game from the render thread; `PetsClient.State`
says current, stale (no keepalive for 3 s) or disconnected. Capability `pets.hud.client`.

## Tests

`KilnHarness.Pets` (dev.32+, [testing.md](testing.md)) runs Kiln's real roster on the kit's world: `kiln.Pets.Join` a player
and `Down` a pet; grant, summon, order and revive through `Pets.*` in `kiln.Run`; read `Bodies`, `Of` and `HostilePairs`; a character is
one player across `kiln.Pets` and `kiln.Taming`. It keeps bodies without game entities (no walking), and has no save receipts
and no owner's view: check those on a local server with `/pet`-style commands like `PetsSample`'s. Lab only: `LabBots` (Kiln.Players, experimental `KILNX001`) can
stand in for a player on a test server; never ship it.

## Rules that bite

[pitfalls.md](pitfalls.md#dev32-additions) has the table. The short list: the API is server-only and tick-thread; every
request needs its own `PetRequest.New()`; a game creature's id, never a GUID; only creatures that walk (enemies, wildlife and
farm animals; wildlife and farm pets never fight); an id lower case with your
mod id in front; revive costs are one plain stack item; decide by `r.Refusal` (`PetRefusal`), never by the `Reason` text.

## The game's own tamed animals: `Animals` (Kiln.Creatures, 0.2.0-dev.32.37+)

Not Kiln's pets: the farm animals and pets the game itself keeps (a goat a player tamed, Captain Whiskers placed from his
item). `Animals` (assembly `Creatures`, server-only, tick thread) reads each one's needs, feeders, bed and home, and
repairs them. Page: `docs/kiln/services/animals.md`; signatures: grep [api-index/Creatures.md](api-index/Creatures.md).

```csharp
if (!Animals.CanRead) return;                           // capability rows animals.read and animals.write
if (!Animals.CanWrite) return;
foreach (var a in Animals.List())                       // AnimalInfo: Kind, Needs, Hungry, Feeders, FeederSearch, Bed, Home...
{
    if (a.Hungry && a.FeederSearch == AnimalSearch.Running)
    {
        var reset = await Animals.Reset(a.Entity);      // what picking it up and putting it down does to its searches and links
        if (!reset.Ok) Log.Info($"{a.Entity} not reset: {reset.Reason}");
    }
    if (!a.HasBed && Animals.BedsFor(a.Entity).FirstOrDefault() is { } bed)
    {
        var given = await Animals.AssignBed(a.Entity, bed.Entity);  // both ends of the link; a sleeper the bed had is displaced
        if (!given.Ok) Log.Info($"{a.Entity} no bed: {given.Reason}");
    }
}
Events.On<AnimalBedLostEvent>(e => Log.Info($"{e.Animal} lost bed {e.Bed}"));  // also AnimalHungryChangedEvent: no polling
using var repair = Animals.AutoRepair();                // opt-in: Kiln resets animals whose feeder search is stuck 60 s
```

- Since 0.2.0-dev.33.19, show `AnimalInfo.DisplayName` (the animal item's name, then the readable `KindName`,
  then "Animal" and the entity id). Compare `Kind` in code. `Item` is `ItemId.None` without a recognized animal item.
  `DisplayNameIn(language)` can use the host's game texts. Dedicated servers normally use the English item catalog.
- `Needs` is the game's own needs bits (`AnimalNeeds.Food` = the hungry icon, `Sleep` = no bed found, `Shelter` = no
  sheltered bed). `FeederSearch == Running` for a long time is the stuck search behind "hungry beside a full bowl".
- `Reset(animal, keepBed = false)` keeps the animal (entity, home, timers) and ends every query through the game's own
  cancel (a few steps; the answer comes after them); `SetHome(animal, World.Position(animal))` does the other half of
  a put-down (its searches look around its home).
- `AssignBed` asks no kind or distance: `Animals.BedsFor(animal)` lists the beds the game's own search would pick from
  (fits, free, usable, within `BedRadius` of home, nearest first); `Fits(animal, target)`, `AnimalTargetInfo.Fits(info)`
  and `Fits(kind)` are the kinds test. Rows: `animals.read`, `animals.write` (`Animals.CanRead`, `CanWrite`). Writes
  answer an `AnimalResult`; a wrong entity throws `ArgumentException` at the call. Entity ids change at every load:
  find animals again with `List()`. An animal's base: `Bases.Of(a.Entity)` (the game counts the base it stands in).
  Its produce (milk, wool, eggs): `AnimalProduce` in Kiln.Taming ([api-taming.md](api-taming.md)). Admins:
  `/creature animals`, `/creature animals reset <entity>`, `/creature animals autorepair on [s]|off`.
