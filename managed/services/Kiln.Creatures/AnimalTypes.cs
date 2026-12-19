// SPDX-License-Identifier: MIT
// The public types of Animals (since 0.2.0-dev.32.37, kiln#257): the game's tamed animals and pets as the game keeps them,
// and their beds and feeders. Guide: docs/kiln/services/animals.md; the game side: docs/re/creatures.md "Tamed animals".
namespace Kiln;

/// <summary>The needs the game counts as unmet for a tamed animal: what its icons show (the game's own needs bits, sent
/// to every player). A set flag is a need it is missing now; <see cref="None"/> is a content animal. Since
/// 0.2.0-dev.32.37.</summary>
[Flags]
public enum AnimalNeeds
{
    /// <summary>Nothing is missing.</summary>
    None = 0,
    /// <summary>It has no bed, or its bed does not count as sheltered.</summary>
    Shelter = 1,
    /// <summary>It found no bed (the game's "Sleep" need).</summary>
    Sleep = 2,
    /// <summary>It is hungry: a meal was due and none of its feeders gave it food.</summary>
    Food = 4,
}

/// <summary>What kind of animal the game says it is (its template's animal type), by the game's names. Feeders and beds
/// name the kinds they serve with the same values. Since 0.2.0-dev.32.37.</summary>
public enum AnimalKind
{
    /// <summary>A kind this Kiln has no name for (a newer game build): see <see cref="AnimalInfo.KindName"/>.</summary>
    Unknown = -1,
    /// <summary>No kind (the game's None).</summary>
    None = 0,
    /// <summary>A fish.</summary>
    Fish,
    /// <summary>Any farm animal (what a farm feeder or pillow names to serve them all).</summary>
    FarmAnimal,
    /// <summary>A hophare.</summary>
    Bunny,
    /// <summary>A fae deer.</summary>
    Catdeer,
    /// <summary>A goat.</summary>
    Goat,
    /// <summary>A dune armadillo.</summary>
    SandDigger,
    /// <summary>A bird (turkey, round-billed sailer).</summary>
    Turkey,
    /// <summary>A yak.</summary>
    Yak,
    /// <summary>A capybara.</summary>
    Capybara,
    /// <summary>Any pet (what a pet bowl or pillow names to serve them all).</summary>
    Pet,
    /// <summary>A cat.</summary>
    Cat,
    /// <summary>A dog.</summary>
    Dog,
    /// <summary>A panda.</summary>
    Panda,
}

/// <summary>What a tamed animal's behaviour is doing now (the game's animal states, by their names). Since
/// 0.2.0-dev.32.37.</summary>
public enum AnimalState
{
    /// <summary>A state this Kiln has no name for (a newer game build).</summary>
    Unknown = -1,
    /// <summary>Not started.</summary>
    Invalid = 0,
    /// <summary>Starting up.</summary>
    Init,
    /// <summary>Starting up.</summary>
    Start,
    /// <summary>Standing idle.</summary>
    Idle,
    /// <summary>Roaming around its home.</summary>
    Roam,
    /// <summary>Sitting.</summary>
    Sitting,
    /// <summary>Asleep or on its way to bed.</summary>
    Sleep,
    /// <summary>Waking up.</summary>
    Wakeup,
    /// <summary>Going to eat or eating.</summary>
    Eating,
    /// <summary>Going to something interesting.</summary>
    Interested,
    /// <summary>Greeting a player.</summary>
    GreetPlayer,
    /// <summary>Getting out of a building cursor's way.</summary>
    AvoidBuildingCursor,
    /// <summary>Getting out of the water.</summary>
    AvoidWater,
    /// <summary>Drinking.</summary>
    DrinkWater,
    /// <summary>Swimming in place.</summary>
    SwimInPlace,
    /// <summary>Finishing a task.</summary>
    FinishTask,
}

/// <summary>Where a tamed animal's search for feeders stands (its food source search and the path checks after it).
/// Since 0.2.0-dev.32.37.</summary>
public enum AnimalSearch
{
    /// <summary>No search runs; the game starts one about every 8 s on its own.</summary>
    Idle,
    /// <summary>A search or a path check runs. One that stays here for a long time is stuck: <see cref="Animals.Reset"/>
    /// ends it.</summary>
    Running,
    /// <summary>The game is ending a search; a new one starts after it.</summary>
    Ending,
}

/// <summary>One tamed animal or pet as the game keeps it now (<see cref="Animals.Find"/>, <see cref="Animals.List"/>): its
/// needs, its feeders, its bed and its home. A snapshot: read again for a newer one. Since 0.2.0-dev.32.37.</summary>
public sealed record AnimalInfo
{
    /// <summary>The animal's entity (it changes at every load, like every entity's).</summary>
    public required EntityId Entity { get; init; }

    /// <summary>Its template's GUID; null when Kiln could not read it.</summary>
    public Guid? Template { get; init; }

    /// <summary>Its template's name (<c>Animal_Pet_Cat_01_Black</c>); null when Kiln could not read it.</summary>
    public string? TemplateName { get; init; }

    /// <summary>The name players see for it, never null or empty: the game name of the animal's own item when it has one
    /// (<see cref="Item"/> — kiln#354; the game's text on a client, its English catalog name on a server), else the readable
    /// <see cref="KindName"/> ("Sand Digger"). The placement helper text never names a tamed animal: the game files farm and
    /// pet animals under PLACEMENT_HELPER_* templates whose catalog names are empty (kiln#303), and a generic placing item
    /// (a bow) never names one either — only the animal's own item does.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource { get; init; }

    /// <summary>Its kind (its template's animal type).</summary>
    public AnimalKind Kind { get; init; }

    /// <summary>The readable name of its kind ("Sand Digger"), "" when its template has none. The game ships no display
    /// text for animal kinds, so this is the kind's name made readable (kiln#354).</summary>
    public string KindName { get; init; } = "";

    /// <summary>The animal's own item (kiln#354): the item (its UsedItem) the game files this animal under when that is an
    /// animal item — a farm animal (<c>Animal_Farming_Goat</c>), a pet (<c>Animal_Pet_Cat_02_Striped</c>) or a baby
    /// (<c>Animal_Baby_Goat</c>). <see cref="ItemId.None"/> when the animal has no such item (a wild-tamed one, an itemless
    /// pet like Dog 04/05): then <see cref="DisplayName"/> is the readable <see cref="KindName"/>. Name it with
    /// <see cref="DisplayNameIn"/> or <c>Items.DisplayName(Item)</c>.</summary>
    public ItemId Item { get; init; }

    /// <summary>The game counts it as a pet (a cat, dog or later kind), not a farm animal: pet bowls and pillows serve it.</summary>
    public bool IsPet { get; init; }

    /// <summary>It is a baby that grows up later.</summary>
    public bool Baby { get; init; }

    /// <summary>What its behaviour is doing now.</summary>
    public AnimalState State { get; init; }

    /// <summary>The needs the game counts as unmet now (what its icons show).</summary>
    public AnimalNeeds Needs { get; init; }

    /// <summary>The hungry icon: <see cref="AnimalNeeds.Food"/> is set.</summary>
    public bool Hungry => (Needs & AnimalNeeds.Food) != 0;

    /// <summary>Its bed counts as sheltered: <see cref="AnimalNeeds.Shelter"/> is not set.</summary>
    public bool Sheltered => (Needs & AnimalNeeds.Shelter) == 0;

    /// <summary>A meal is due: the game takes food from one of <see cref="Feeders"/> at its next feeding check, and counts
    /// it hungry when none has any.</summary>
    public bool MealDue { get; init; }

    /// <summary>The feeders it eats from (up to 8): the ones its last search found with food, within reach. Empty when it
    /// found none. A meal is taken from the first that has food; it need not walk there.</summary>
    public IReadOnlyList<EntityId> Feeders { get; init; } = [];

    /// <summary>Where its search for feeders stands. A search that stays <see cref="AnimalSearch.Running"/> blocks every
    /// later one (the "hungry beside a full bowl" case): <see cref="Animals.Reset"/> ends it.</summary>
    public AnimalSearch FeederSearch { get; init; }

    /// <summary>Its bed (the animal's side of the link); <see cref="EntityId.None"/> when it has none. The game does not
    /// save it: after a load the animal looks for one again.</summary>
    public EntityId Bed { get; init; }

    /// <summary>It has a bed.</summary>
    public bool HasBed => !Bed.IsNone;

    /// <summary>Beds its last path checks could not reach (up to 4). The game skips each for 30 s after its check.</summary>
    public IReadOnlyList<EntityId> UnreachableBeds { get; init; } = [];

    /// <summary>What it walks to or uses now (a bed, a feeder, something interesting); <see cref="EntityId.None"/> when nothing.</summary>
    public EntityId Target { get; init; }

    /// <summary>Its home, null when it has none: where it was placed or tamed (saved with the world). Its searches for beds
    /// and feeders look around it: a bed farther than <see cref="BedRadius"/> from it is never found
    /// (<see cref="Animals.SetHome"/> moves it).</summary>
    public WorldPosition? Home { get; init; }

    /// <summary>How far from <see cref="Home"/> its bed search looks, in metres (its template's); 0 when unknown.</summary>
    public float BedRadius { get; init; }

    /// <summary>How far from <see cref="Home"/> its other searches look (feeders, things of interest), in metres (its
    /// template's); 0 when unknown.</summary>
    public float SearchRadius { get; init; }

    /// <summary>This animal's name in <paramref name="language"/> (null: the game's text language): the game text of
    /// <see cref="Item"/>'s name in that language when the animal has its own item (kiln#354) — item names are localized in
    /// all 15 game languages — else <see cref="DisplayName"/> (the readable kind name, which the game does not localize).</summary>
    public string DisplayNameIn(string? language) =>
        !Item.IsNone ? DisplayNames.Item(Item.Value, null, language).Name : DisplayName;

    /// <summary>The game's raw animal type value (internal: <see cref="AnimalTargetInfo.Fits(AnimalInfo)"/>).</summary>
    internal int RawKind { get; init; }
}

/// <summary>One bed or feeder for tamed animals (<see cref="Animals.Target"/>, <see cref="Animals.Targets"/>): what it
/// serves and who uses it. A snapshot. Since 0.2.0-dev.32.37.</summary>
public sealed record AnimalTargetInfo
{
    /// <summary>The bed's or feeder's entity.</summary>
    public required EntityId Entity { get; init; }

    /// <summary>Its template's GUID; null when Kiln could not read it.</summary>
    public Guid? Template { get; init; }

    /// <summary>Its template's name (<c>Animal_Pet_Housing_Sleeping_Bed_Cat</c>); null when Kiln could not read it.</summary>
    public string? TemplateName { get; init; }

    /// <summary>The name players see for it, never null or empty: the name of the item that placed it (a placed bed or
    /// feeder — the game's text of the item on a client, its English catalog name on a server; since 0.2.0-dev.33.7),
    /// else its template's display name, else one made from the template's name.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource { get; init; }

    /// <summary>It is a bed (a pillow).</summary>
    public bool IsBed { get; init; }

    /// <summary>It is a feeder (a bowl or trough).</summary>
    public bool IsFood { get; init; }

    /// <summary>The kinds it serves; empty: every kind. <see cref="AnimalKind.FarmAnimal"/> serves every farm animal and
    /// <see cref="AnimalKind.Pet"/> every pet.</summary>
    public IReadOnlyList<AnimalKind> Kinds { get; init; } = [];

    /// <summary>The first nonzero <c>itemId</c> in slot order in the feeder template's first
    /// <c>ItemCollectionComponent</c> (since 0.2.0-dev.33.10). Kiln skips category-only slots and returns
    /// <see cref="ItemId.None"/> for non-feeders, unreadable templates and collections with no explicit item
    /// (including the Cozy Winter piglet trough). Use <c>Items.DisplayName(target.FoodItem)</c> to name it.</summary>
    /// <remarks>This describes the template. At meal time the game takes one item by the first occupied
    /// inventory slot's id, which can differ on a multi-slot feeder.</remarks>
    public ItemId FoodItem { get; init; }

    /// <summary>The game counts it usable (false while it stands in water).</summary>
    public bool Available { get; init; }

    /// <summary>The animal it is linked to (a bed's sleeper, a feeder's eater while it goes there); <see cref="EntityId.None"/>
    /// when free.</summary>
    public EntityId Occupant { get; init; }

    /// <summary>Where it stands; null when unknown.</summary>
    public WorldPosition? Position { get; init; }

    /// <summary>Whether the game counts the place sheltered (its own shelter check); null when it has no shelter check.</summary>
    public bool? Sheltered { get; init; }

    /// <summary>The game's raw kinds mask (internal: <see cref="Fits(AnimalInfo)"/>).</summary>
    internal int RawKinds { get; init; }

    /// <summary>Whether it serves <paramref name="animal"/>'s kind: the test the game's own searches make (its kinds,
    /// FarmAnimal for every farm animal, Pet for every pet, none for all). <see cref="Animals.AssignBed"/> does not ask it;
    /// <see cref="Animals.BedsFor"/> lists the beds that pass it and the rest of the game's search.</summary>
    public bool Fits(AnimalInfo animal)
    {
        ArgumentNullException.ThrowIfNull(animal);
        return AnimalLayout.Serves(RawKinds, animal.RawKind);
    }

    /// <summary>Whether it serves animals of <paramref name="kind"/> (the same test as <see cref="Fits(AnimalInfo)"/>).
    /// <see cref="AnimalKind.Unknown"/> fits only a bed or feeder for every kind.</summary>
    public bool Fits(AnimalKind kind) => AnimalLayout.Serves(RawKinds, (int)kind);
}

/// <summary>A tamed animal turned hungry, or was fed and is no longer (the game's Food need, the hungry icon). Kiln looks
/// about once a second while a mod listens; an animal it sees for the first time (a load, one streamed in) raises
/// nothing: read <see cref="Animals.List"/> for those. Posted on the tick thread. Server only. Since 0.2.0-dev.32.37.</summary>
public sealed class AnimalHungryChangedEvent : KilnEvent, IEntityEvent
{
    internal AnimalHungryChangedEvent(EntityId animal, bool hungry, AnimalNeeds needs)
    {
        Animal = animal;
        Hungry = hungry;
        Needs = needs;
    }

    /// <summary>The animal.</summary>
    public EntityId Animal { get; }

    /// <summary>It is hungry now (<see cref="AnimalNeeds.Food"/> is set); false: it ate.</summary>
    public bool Hungry { get; }

    /// <summary>All its unmet needs now.</summary>
    public AnimalNeeds Needs { get; }

    /// <summary>About <see cref="Animal"/> (an <see cref="EventFilter.Entities"/> filter).</summary>
    public bool Involves(EntityId entity) => entity == Animal;
}

/// <summary>A tamed animal lost its bed: it had one and has none now (the game let go of it, a path check failed, the
/// bed went, another animal was given it, a mod took it). Kiln looks about once a second while a mod listens; the bed
/// the game does not save (every load starts without one) raises nothing at a load. Posted on the tick thread. Server
/// only. Since 0.2.0-dev.32.37.</summary>
public sealed class AnimalBedLostEvent : KilnEvent, IEntityEvent
{
    internal AnimalBedLostEvent(EntityId animal, EntityId bed)
    {
        Animal = animal;
        Bed = bed;
    }

    /// <summary>The animal.</summary>
    public EntityId Animal { get; }

    /// <summary>The bed it had (it may be gone).</summary>
    public EntityId Bed { get; }

    /// <summary>About <see cref="Animal"/> or <see cref="Bed"/> (an <see cref="EventFilter.Entities"/> filter).</summary>
    public bool Involves(EntityId entity) => entity == Animal || entity == Bed;
}

/// <summary>The answer to a write of <see cref="Animals"/>, after the game took it (a step or two; <see cref="Animals.Reset"/> a few more).
/// Since 0.2.0-dev.32.37.</summary>
public sealed record AnimalResult : IKilnResult
{
    /// <summary>Every write was taken (or there was nothing to change).</summary>
    public bool Ok { get; init; }

    /// <summary>Why not, when not <see cref="Ok"/>; null otherwise.</summary>
    public string? Reason { get; init; }

    /// <summary>The animal.</summary>
    public EntityId Animal { get; init; }

    /// <summary>The bed it was given (<see cref="Animals.AssignBed"/>); <see cref="EntityId.None"/> otherwise.</summary>
    public EntityId Bed { get; init; }

    /// <summary>The animal that lost <see cref="Bed"/> to it; <see cref="EntityId.None"/> when the bed was free.</summary>
    public EntityId Displaced { get; init; }

    /// <summary>The game's answer to each write, in the order they were asked.</summary>
    public IReadOnlyList<WorldWriteResult> Writes { get; init; } = [];
}
