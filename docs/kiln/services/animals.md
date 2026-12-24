# Animals: tamed animals' needs, feeders, beds and homes (Kiln.Creatures, since 0.2.0-dev.32.37)

The game's tamed farm animals and pets (goats, yaks, hophares, cats, dogs...) for server mods: read each one's needs
(the hungry icon), the feeders it eats from, its bed and its home, and repair what the game left wrong: reset its
searches and links the way picking it up and putting it down does, give it a bed, take its bed, move its home. Asked
for in kiln#257 (Lumenlytics): pets and farm animals stay hungry beside a full feeder, and lose their beds after a
reload or a fast travel; the players' workaround is to pick the animal up and put it down.

Kiln owns the game side: a mod names an animal and a bed by their entities, never a game component, field or offset.
These are the game's own animals, not Kiln's pets ([pets.md](pets.md): Kiln.Pets' owned records and bodies) and not
the roster villagers ([survivors.md](survivors.md)).

| Layer | File |
|---|---|
| Managed | `managed/services/Kiln.Creatures/Animals.cs` (API, capability rows, the game side), `AnimalTypes.cs` (public types and events), `AnimalLayout.cs` (the layout from the game's reflection and the edits), `AnimalRuntime.cs` (Reset's steps, the watch behind the events, AutoRepair), `CreatureCommands.cs` (`/creature animals`) |
| Native | `native/services/creatures/program.cpp`: kiln.creatures declares its tracked writes of `DynamicAnimal`, `NpcCommon`, `DynamicAnimalTarget` and `AnimalSaved` |
| Tests | `managed/tests/Kiln.Creatures.Tests/AnimalsTests.cs` (a fake game with the game's food program), `PlacedItemNameTests.cs` (animal names, the shipped item catalog and TestKit language tables), `mods/tests/animals-lab/` (lab with a bot player: `run.sh`, `drive.py`) |
| Engine facts | [docs/re/creatures.md](../../re/creatures.md) "Tamed animals: needs, feeders, beds" |

## The API

```csharp
foreach (var a in Animals.List())                      // every tamed animal and pet in the world
{
    if (a.Hungry && a.FeederSearch == AnimalSearch.Running)
        await Animals.Reset(a.Entity);                 // the pick-up/put-down repair
    if (!a.HasBed && Animals.BedsFor(a.Entity).FirstOrDefault() is { } bed)
        await Animals.AssignBed(a.Entity, bed.Entity); // give a pillow back: the nearest the game's own search would pick
}

Events.On<AnimalBedLostEvent>(e => Log.Info($"{e.Animal} lost its bed {e.Bed}"));  // no polling needed
using var repair = Animals.AutoRepair(TimeSpan.FromSeconds(60));                    // or let Kiln reset stuck animals
```

Read the world on the server tick thread, either on a dedicated server or on the host of a solo or co-op game.
A joined client cannot call `Animals.List()` or `Animals.Find()` to read the server's animals.

| Member | Capability | What it does |
|---|---|---|
| `Animals.List()`, `Find(animal)` | `animals.read` | Every tamed animal (or one) with its needs, feeders, bed and home: `AnimalInfo` |
| `Animals.Targets()`, `Target(entity)` | `animals.read` | Every bed and feeder for animals (or one): `AnimalTargetInfo` |
| `Animals.BedsFor(animal)` | `animals.read` | The beds the game's own bed search would pick from, nearest first |
| `Animals.Fits(animal, target)`, `AnimalTargetInfo.Fits(animal)`, `Fits(kind)` | `animals.read` (the first) | The game's kinds test |
| `Animals.Reset(animal, keepBed = false)` | `animals.write` | What picking it up and putting it down does to its searches and links, keeping the animal |
| `Animals.AssignBed(animal, bed)`, `UnassignBed(animal)` | `animals.write` | Both ends of the bed link, the way the game makes it; a sleeper the bed had is displaced |
| `Animals.SetHome(animal, home)` | `animals.write` | Its home: where it roams and where its bed and feeder searches look |
| `Animals.AutoRepair(stuckFor = 60 s)`, `AutoRepairAfter` | `animals.write` | Opt-in: Kiln resets every animal whose feeder search is stuck that long |
| `AnimalHungryChangedEvent`, `AnimalBedLostEvent` | | An animal turned hungry or ate; an animal lost its bed |
| `Animals.CanRead`, `CanWrite` | | The capabilities, any thread |

Every write is answered by an `AnimalResult` (`Ok`, `Reason`, `Animal`, `Bed`, `Displaced`, and the game's answer to
each write in `Writes`) once the game took it, a step or two later (`Reset`: usually within 5 steps, below). A call with something that is not a tamed animal
(or, for `AssignBed`, a bed that is not a bed for animals) throws `ArgumentException` at the call, before anything is
written. Entity ids change at every load, as every entity's do: look animals up again with `List()` after a load.

### What the game keeps, and what the reads say

**`AnimalInfo`** includes `Entity`, `Template`, `TemplateName`, `DisplayName`, `Kind` (an `AnimalKind` such as
`Goat`, `Yak`, `Cat` or `Dog`), `KindName`, `Item`, `IsPet`, `Baby`, `State` (an `AnimalState` such as `Idle`, `Roam`,
`Sleep` or `Eating`) and the following fields.

- **`Needs`** (`AnimalNeeds` flags): the needs the game counts as unmet, the bits its icons show to every player.
  `Food`: a meal was due and none of its feeders gave it food (`Hungry`). `Sleep`: its bed search found none.
  `Shelter`: it has no bed or its bed does not count as sheltered (`Sheltered` is the opposite).
- **`Feeders`**: the feeders it eats from, up to 8: the ones its last search found with food, within reach. A meal is
  taken from the first that has food, and the animal need not walk there. `MealDue`: the next feeding check takes a
  meal.
- **`FeederSearch`** (`AnimalSearch`): the game searches for feeders about every 8 s, but only when no search or path
  check runs. `Running` for a long time means one never finished, and every later search waits behind it: that is the
  "hungry beside a full bowl" case. `Reset` ends it.
- **`Bed`**, `HasBed`: the animal's side of the bed link. The game does not save it: after every load the animal looks
  for a bed again. **`UnreachableBeds`**: beds its path check could not reach (the game skips each for 30 s).
- **`Target`**: what it walks to or uses now (a bed, a feeder, something of interest).
- **`Home`**, `BedRadius`, `SearchRadius`: its home is where it was placed (or tamed), saved with the world. Its bed
  search looks within `BedRadius` of the home, its feeder search within `SearchRadius`: a bed farther away is never
  found.

**Animal names since 0.2.0-dev.33.19** (kiln#354). Show `AnimalInfo.DisplayName` to players. It never returns
null, an empty string or the placement helper's name. Kiln chooses the first available name in this order.

1. The name of the animal's own item. Two goats can be "Common Goat" and "Frizzy Goat". A baby can be
   "Baby Common Goat", and a striped cat can be "Tyger".
2. The readable `KindName`, such as "Sand Digger", for an animal tamed in the wild, a pet without an item or
   an item without a name. The game has no translations for these kind names. Use `Kind` to compare kinds.
3. "Animal" followed by the entity id if the kind is also unavailable (`KindName` is empty).

`Item` gives the `ItemId` from `UsedItem` when Kiln's shipped catalog identifies a farm animal, pet or baby.
Kiln excludes pet bowls and pillows even though their names also start with `Animal_Pet_`. An unrecognized
or missing item gives `ItemId.None`. An item with missing text keeps its id.

On a host, `DisplayName` uses the host's game language when the text is loaded. `DisplayNameIn("de-de")` looks up
the item again in German. Pass null or an empty string for the current game language. A missing translation
falls back to the English item name, then the snapshot's `DisplayName`. A dedicated server has no client
language tables and normally returns the English catalog name. To show each player their own language, a mod
can send the item id and fallback name to its client and look up the item there.

**`AnimalTargetInfo`**: `Entity`, `Template`, `TemplateName`, `DisplayName`, `IsBed`, `IsFood`, `Kinds` (empty: every
kind; `FarmAnimal` serves every farm animal, `Pet` every pet), `FoodItem` (see below), `Available` (false while it stands
in water), `Occupant` (a bed's sleeper; a feeder's eater while it goes there), `Position`, `Sheltered` (the place's own
shelter check, null without one), `Fits(animal)` and `Fits(kind)`: the kinds test the game's own searches make (`Animals.Fits(animal,
target)` takes the two entities). `Animals.BedsFor(animal)` runs the rest of the game's bed search too: the beds that fit
its kind, are usable (not in water), are free or its own, and stand within `BedRadius` of its home, nearest to the animal
first. Since 0.2.0-dev.33.7, `DisplayName` uses the name of the item that placed the bed or feeder. Any placing
item qualifies. If its name is unavailable, Kiln uses the template's display name or derives one from its name.

**`FoodItem`** (since 0.2.0-dev.33.10) gives the first nonzero `itemId` in the feeder template's first
`ItemCollectionComponent`, in slot order. If slot 0 names only a category and slots 1 and 2 name items, Kiln returns
slot 1's item. A bed or other non-feeder, an unreadable template and a collection with no explicit item all give
`ItemId.None`. The Cozy Winter piglet trough is category-only. Use `IsFood` to identify feeders even when
`FoodItem.IsNone` is true. The [meal check](creatures.md#feeders-and-meals) uses the actual inventory.

### Reset: what picking an animal up and putting it down does

Picking up an animal is the building tool's dismantle: the animal becomes its item again. Putting it down places a new
entity from its template, with fresh searches, no links, and the place as its home. The game frees every query of the
old entity as it destroys it. `Reset` does the same to the searches and links and keeps the animal itself (its entity,
its home, its food and breeding times, any data a mod keeps on it):

- its bed is let go on both ends (unless `keepBed`), and every bed and feeder linked to it is let go;
- what it walks to is let go when that is one of them;
- the beds it could not reach are forgotten, and it may look for a bed at once;
- a feeder search or path check that runs is ended the game's own way: its status says Canceled, and the game's food
  program cancels the query at its next step;
- its bed and target search's query is ended by the game's own cancel too, then the search forgets it and asks a new
  one at its next search (the game keeps polling a query that answered nothing and never asks another, so a query
  that never answers leaves the animal bedless), and the bed it found last is no longer skipped;
- a new feeder search starts.

The bed search's query goes through the game's cancel, never dropped: the game keeps every range query in one table for
the world (at most 2048 at once) until its cancel or the destruction of the entity that asked it, so a query id cleared
behind its back would hold a place there for as long as the animal lives. The animal has no cancel of its own for that
query outside a search, so Reset hands it to the feeder search's query slot with status Canceled once that slot is free,
where the game's food program cancels it with the same range query cancel, for the same animal, as the bed search
does ([re/creatures.md](../../re/creatures.md) 20). That takes a few steps: Kiln's service tick makes one change per
step, each on the live bytes and only while they are still as it saw them (a query the game ended itself meanwhile is
not cancelled again; a cancel the game's search trigger wrote over in the same step is made again). The answer comes
when every step is done, usually within 5 steps; a Reset the game does not take within 30 s answers
not `Ok` with the step it stopped at.

The game's own behaviour goes on from there: it finds a bed at its next search when one is free within its bed radius
and a player is within 150 m (without one the game pauses the animals' behaviour, the bed search with it), and eats as
soon as the new feeder search finds a feeder with food (meals need no player). Putting it down also moves its home; do
that part with `SetHome(animal, World.Position(animal))` when it is wanted. Calling `Reset` on an animal that has
nothing wrong costs a new search and, without `keepBed`, a new bed search (it usually picks the same bed).

### Events and AutoRepair

`AnimalHungryChangedEvent` (`Animal`, `Hungry`, `Needs`) comes when an animal's Food need is set or cleared, and
`AnimalBedLostEvent` (`Animal`, `Bed`) when an animal that had a bed has none (the game let go of it, its path check
failed, the bed went, another animal was given it, a mod took it). Both are `IEntityEvent`s: an `EventFilter.Entities`
filter picks one animal (or, for a bed lost, the bed). The game raises nothing for these, so Kiln looks: one pass over
the tamed animals about once a second while some mod listens (a few bytes per animal read in place; nothing when no one
listens). An animal Kiln sees for the first time raises nothing (after a load every animal is new, and none has a bed
until its search finds one): read `List()` for those.

`Animals.AutoRepair(stuckFor)` is mechanism a mod (or an admin) turns on; Kiln never repairs on its own. While on, every
tamed animal whose feeder search has waited on one query for `stuckFor` (default 60 s, tested from 5 s up; shorter positive durations warn once and run as asked, [limits](../modding/limits.md#known-to-work-and-above-it); a healthy search
ends within a second, and each new search has a new query) is given `Reset(animal, keepBed: true)`, at most once per
`stuckFor`, with a line in kiln.log (`Animals.AutoRepair resets ...`). It returns an `IDisposable`: dispose it (or unload
the mod) to take the request back. Several requests: the shortest threshold counts (`Animals.AutoRepairAfter`, null
when off). A stuck bed search is not repaired on its own: a bed search that answered nothing looks the same whether its
query is lost or no bed is free; call `Reset` when a free bed that `BedsFor` lists stays unused.

### Commands

`/creature animals` (admins, with `/creature`) lists the tamed animals with their needs, bed, feeders and search, and
AutoRepair's state; `/creature animals reset <entity>` resets one (the answer goes to kiln.log); `/creature animals
autorepair on [seconds]` / `off` turns the command's own AutoRepair request on or off (until the server stops).

### Beds

`AssignBed` makes the link the game makes when its search finds a bed: the animal's bed, and the bed's sleeper. Its old
bed is let go. An animal the bed had is displaced (`AnimalResult.Displaced`): it loses the bed and looks for another.
Kiln asks neither the kind nor the distance (mechanism, not policy): a cat may have a farm pillow, and a pillow across
the map is given as asked. To stay within the game's own rules, pick from `BedsFor(animal)` or test `Fits` first. The
game's own rules still run after it: a bed standing in water is let go (the bed's `animal_target` upkeep). The game
checks the path only to a bed its own search found (it adds its reachability check there), so a bed given by
`AssignBed` that the animal cannot walk to stays its bed. `UnassignBed` takes both ends; the game looks for a bed again on its own within seconds
when the animal is awake, and may give it the same one.

### Home

`SetHome` writes the animal's home (saved with the world): where it roams, and the centre of its bed and feeder
searches. Kiln checks that the place is in the world (10240 m east and south, 2560 m up, 512 m to spare) and is not
(0, 0, 0), the game's "no home"; not that the animal can stand there.

## Capabilities

| Row | On when |
|---|---|
| `animals.read` | kiln.types is running and the game's reflection has the tamed animals' layout (`DynamicAnimal`, `AnimalSaved`, `NpcCommon`, `DynamicAnimalTarget`, `AnimalTarget`) |
| `animals.write` | `animals.read`, `world.tracked_writes`, and kiln.creatures (0.2.0-dev.32.37 or later) declared its tracked writes of the animals' components at start |

The layout is read from the running build's own reflection, never a fixed offset, so a game update that keeps the
names keeps the API working. The writes are tracked writes under kiln.creatures' own declared name: the save and the
game's write tracking see them, and a mod lists nothing in its kiln.mod.json.

## Which base an animal belongs to

The game counts a tamed animal as a member of the base it stands in: its `register_animal_in_base_server` program looks
up the base of the animal's position about every 32 steps and keeps (animal, base, kind, baby) in the base's list
([re/creatures.md](../../re/creatures.md) 20). `Bases.Of(animal)` (Kiln.Blocks, `stations.read`) is the same lookup,
at once: `Bases.Of(a.Entity)?.Id`. An animal outside every base belongs to none.

## Farm-animal produce (Kiln.Taming)

`Animals` is the animal itself: needs, feeders, beds, home and their repairs. What a farm animal produces (milk, wool,
eggs: the game's refill into its own inventory, its cycle and speed) is `AnimalProduce` in Kiln.Taming
([taming.md](taming.md), "Farm-animal produce", from 0.2.0-dev.32.37). Both take the same entities and count the same
animals as tamed (the game's `IsTame`): `AnimalProduce.All()` (its default `ProducerKinds.TamedAnimals`) and
`Animals.List()` list the same farm animals; `Animals.List()` also has the pets, which produce nothing. Naming: the
animal-first API reads like `Villagers` and `Survivors` (`List`, `Find`), the produce API like `Stations` (`All`,
`Read`).

## Not covered (yet)

- Why a search never finished (a lost query) is not visible beyond `FeederSearch`; the bed search's own query is not
  shown (one that answered nothing looks the same whether it is lost or no bed is free).
- A path check for a bed given by `AssignBed` (the game makes it only after its own search).
