// SPDX-License-Identifier: MIT
// Animals (since 0.2.0-dev.32.37, kiln#257): the game's tamed farm animals and pets for server mods. Read each one's
// needs, feeders, bed and home; reset its searches and links the way picking it up and putting it down does; give it a
// bed, take its bed, move its home. Kiln owns the game side: the layout comes from the running build's reflection
// (AnimalLayout), the writes go through kiln.world's tracked writes under kiln.creatures' own declared name
// (native/services/creatures/program.cpp), so a mod names no game component and lists nothing in its kiln.mod.json.
// Guide: docs/kiln/services/animals.md.
using System.Numerics;

namespace Kiln;

/// <summary>The game's tamed farm animals and pets: their needs (the hungry icon), the feeders they eat from, their beds
/// and their homes; and the repairs a mod can make: <see cref="Reset"/> (what picking an animal up and putting it down
/// does to its searches and links), <see cref="AssignBed"/>, <see cref="UnassignBed"/>, <see cref="SetHome"/>. Server side
/// (a dedicated server or a hosted game's host), tick thread. Since 0.2.0-dev.32.37.</summary>
/// <remarks>Kiln adds no rule of its own: a mod may give any animal any bed, and the game's own behaviour goes on from
/// there. Every write is answered by an <see cref="AnimalResult"/> once the game took it (a step or two; a few more for
/// <see cref="Reset"/>). Changes come as <see cref="AnimalHungryChangedEvent"/> and <see cref="AnimalBedLostEvent"/>.
/// Entity ids change at every load, as every entity's do: find animals again with <see cref="List"/> after a load. The
/// base an animal belongs to is the base it stands in, as the game counts it: <c>Bases.Of(animal)</c> (Kiln.Blocks).
/// What a farm animal produces is <c>AnimalProduce</c> (Kiln.Taming).</remarks>
[ServerOnly]
public static class Animals
{
    /// <summary>The capability of the reads: the game's tamed animals' layout is known on this build (kiln.types).</summary>
    public const string ReadCapability = "animals.read";
    /// <summary>The capability of the writes (<see cref="Reset"/>, <see cref="AssignBed"/>, <see cref="UnassignBed"/>,
    /// <see cref="SetHome"/>): the reads, and kiln.creatures declared its tracked writes of the animals' components (it
    /// needs <c>world.tracked_writes</c>).</summary>
    public const string WriteCapability = "animals.write";

    /// <summary>The reads work here (<see cref="ReadCapability"/>). Any thread.</summary>
    [CapabilityGuard(ReadCapability)]
    public static bool CanRead => AnimalCaps.Report().Read;

    /// <summary>The writes work here (<see cref="WriteCapability"/>). Any thread.</summary>
    [CapabilityGuard(WriteCapability)]
    public static bool CanWrite => AnimalCaps.Report().Write;

    /// <summary>Every tamed animal and pet in the server world now, with its needs, feeders, bed and home. Empty before
    /// the world's first step.</summary>
    /// <exception cref="KilnUnavailableException"><c>animals.read</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(ReadCapability)]
    public static IReadOnlyList<AnimalInfo> List()
    {
        var (g, l) = AnimalCaps.UseRead("Animals.List");
        var list = new List<AnimalInfo>();
        foreach (var e in g.Find("DynamicAnimal"))
            if (AnimalReads.Animal(g, l, e) is { } a) list.Add(a);
        return list;
    }

    /// <summary>The tamed animal or pet <paramref name="animal"/> is, now; null when it is none (no such entity, a wild
    /// animal, not an animal).</summary>
    /// <exception cref="KilnUnavailableException"><c>animals.read</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(ReadCapability)]
    public static AnimalInfo? Find(EntityId animal)
    {
        if (animal.IsNone) return null;
        var (g, l) = AnimalCaps.UseRead("Animals.Find");
        return AnimalReads.Animal(g, l, animal);
    }

    /// <summary>Every bed and feeder for tamed animals in the server world now (pillows, bowls, troughs), with the kinds
    /// it serves and the animal it is linked to.</summary>
    /// <exception cref="KilnUnavailableException"><c>animals.read</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(ReadCapability)]
    public static IReadOnlyList<AnimalTargetInfo> Targets()
    {
        var (g, l) = AnimalCaps.UseRead("Animals.Targets");
        var list = new List<AnimalTargetInfo>();
        foreach (var e in g.Find("DynamicAnimalTarget"))
            if (AnimalReads.Target(g, l, e) is { } t) list.Add(t);
        return list;
    }

    /// <summary>The bed or feeder <paramref name="target"/> is, now; null when it is none.</summary>
    /// <exception cref="KilnUnavailableException"><c>animals.read</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(ReadCapability)]
    public static AnimalTargetInfo? Target(EntityId target)
    {
        if (target.IsNone) return null;
        var (g, l) = AnimalCaps.UseRead("Animals.Target");
        return AnimalReads.Target(g, l, target);
    }

    /// <summary>Resets the animal's searches and links the way picking it up and putting it down does, and keeps the
    /// animal (its entity, its home, its food and breeding times): it lets go of its bed (unless
    /// <paramref name="keepBed"/>) and of any bed or feeder linked to it, forgets the beds it could not reach, ends a
    /// feeder search that runs, ends its bed and target search's query and lets it ask a new one, and starts a new feeder
    /// search. Every query is ended by the game's own cancel, as for a picked-up animal, never dropped behind its back.
    /// The game then looks for a bed at once when one is free within <see cref="AnimalInfo.BedRadius"/> of the home and a
    /// player is near (the game's animal behaviour pauses without one), and eats as soon as the new feeder search finds
    /// a feeder with food. The one call for an animal that stays hungry beside a full feeder or has lost its bed.</summary>
    /// <param name="animal">A tamed animal or pet.</param>
    /// <param name="keepBed">Keep its bed and its link to it (still forgetting unreachable beds and restarting the
    /// searches).</param>
    /// <returns>The answer, once the game took every step of it: usually within 5 steps; up to 30 s (then not
    /// <see cref="AnimalResult.Ok"/>) when the game does not end a query.</returns>
    /// <remarks>Putting an animal down also makes the place its home; <see cref="SetHome"/> does that part when wanted
    /// (<c>SetHome(animal, World.Position(animal))</c>). <see cref="AutoRepair"/> makes the call for every animal whose
    /// feeder search is stuck.</remarks>
    /// <exception cref="ArgumentException"><paramref name="animal"/> is not a tamed animal now.</exception>
    /// <exception cref="KilnUnavailableException"><c>animals.write</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update.</exception>
    [TickThreadOnly, RequiresCapability(WriteCapability)]
    public static Task<AnimalResult> Reset(EntityId animal, bool keepBed = false)
    {
        const string api = "Animals.Reset";
        var (g, l) = AnimalCaps.UseWrite(api);
        var a = AnimalReads.Animal(g, l, animal) ?? throw NotAnimal(api, animal);
        return AnimalRuntime.Reset(g, l, a, keepBed);
    }

    /// <summary>Turns Kiln's automatic repair on: every tamed animal whose feeder search has waited on one query for
    /// <paramref name="stuckFor"/> or longer (the "hungry beside a full bowl" case) is given <see cref="Reset"/>
    /// (keeping its bed), at most once per <paramref name="stuckFor"/>, with a line in kiln.log. Off until a mod (or an
    /// admin with <c>/creature animals autorepair</c>) turns it on: Kiln repairs nothing on its own. When several ask,
    /// the shortest threshold counts (<see cref="AutoRepairAfter"/>). Kiln looks about once a second.</summary>
    /// <param name="stuckFor">How long one search may wait before the animal is reset (default 60 s; at least 5 s). A
    /// healthy search ends within a second.</param>
    /// <returns>Dispose it to take your request back; your mod's unload takes it back too.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="stuckFor"/> is under 5 s.</exception>
    /// <exception cref="KilnUnavailableException"><c>animals.write</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(WriteCapability)]
    public static IDisposable AutoRepair(TimeSpan? stuckFor = null)
    {
        var after = stuckFor ?? AnimalRuntime.DefaultStuck;
        if (after < TimeSpan.FromSeconds(5))
            throw new ArgumentOutOfRangeException(nameof(stuckFor), after, "Animals.AutoRepair: at least 5 s (a healthy search takes about a second)");
        _ = AnimalCaps.UseWrite("Animals.AutoRepair");
        return AnimalRuntime.AddRepair(after, ModContext.CurrentMod);
    }

    /// <summary>The threshold <see cref="AutoRepair"/> works with now: the shortest any mod or admin asked for; null when
    /// it is off. Any thread.</summary>
    public static TimeSpan? AutoRepairAfter => AnimalRuntime.AutoRepairAfter;

    /// <summary>Whether <paramref name="target"/> serves <paramref name="animal"/>'s kind (the game's own kinds test, as
    /// <see cref="AnimalTargetInfo.Fits(AnimalInfo)"/>); false when either is not what it should be.</summary>
    /// <exception cref="KilnUnavailableException"><c>animals.read</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(ReadCapability)]
    public static bool Fits(EntityId animal, EntityId target)
    {
        var (g, l) = AnimalCaps.UseRead("Animals.Fits");
        return !animal.IsNone && !target.IsNone && AnimalReads.Animal(g, l, animal) is { } a && AnimalReads.Target(g, l, target) is { } t && t.Fits(a);
    }

    /// <summary>The beds the game's own bed search would pick from for <paramref name="animal"/>, nearest to it first:
    /// beds that serve its kind (<see cref="AnimalTargetInfo.Fits(AnimalInfo)"/>), are usable (not in water), are free or
    /// already its own, and stand within <see cref="AnimalInfo.BedRadius"/> of its home (all of them when it has no home
    /// or its radius is unknown). For <see cref="AssignBed"/>, which asks none of this itself. Empty for an entity that
    /// is not a tamed animal.</summary>
    /// <exception cref="KilnUnavailableException"><c>animals.read</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly, RequiresCapability(ReadCapability)]
    public static IReadOnlyList<AnimalTargetInfo> BedsFor(EntityId animal)
    {
        var (g, l) = AnimalCaps.UseRead("Animals.BedsFor");
        if (animal.IsNone || AnimalReads.Animal(g, l, animal) is not { } a) return [];
        var at = g.Position(animal);
        var list = new List<(AnimalTargetInfo Bed, double Distance)>();
        foreach (var e in g.Find(AnimalComponents.Target))
        {
            if (AnimalReads.Target(g, l, e) is not { IsBed: true, Available: true } t || !t.Fits(a)) continue;
            if (!t.Occupant.IsNone && t.Occupant != animal) continue;
            if (a.Home is { } home && a.BedRadius > 0 && (t.Position is not { } p || Distance(p, home) > a.BedRadius)) continue;
            list.Add((t, at is { } here && t.Position is { } q ? Distance(here, q) : double.MaxValue));
        }
        return list.OrderBy(x => x.Distance).ThenBy(x => x.Bed.Entity.Value).Select(x => x.Bed).ToList();
    }

    private static double Distance(WorldPosition a, WorldPosition b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>Gives the animal <paramref name="bed"/>, the way the game links an animal to the bed its search found
    /// (both ends: the animal's bed and the bed's sleeper). Its old bed is let go. An animal the bed had is displaced: it
    /// loses the bed and looks for another. Kiln asks neither whether the bed serves the animal's kind nor how far it is
    /// (mechanism, not policy): <see cref="BedsFor"/> lists the beds the game's own search would pick from, and
    /// <see cref="Fits(EntityId, EntityId)"/> / <see cref="AnimalTargetInfo.Fits(AnimalInfo)"/> make the kinds test. The
    /// game's own rules go on from here: it lets go of a bed that stands in water, and keeps a bed it cannot walk to (the
    /// game checks the path only to a bed its own search found).</summary>
    /// <param name="animal">A tamed animal or pet.</param>
    /// <param name="bed">A bed for animals (<see cref="AnimalTargetInfo.IsBed"/>).</param>
    /// <returns>The answer, with <see cref="AnimalResult.Displaced"/>, after the game took the writes.</returns>
    /// <exception cref="ArgumentException"><paramref name="animal"/> is not a tamed animal, or <paramref name="bed"/> not
    /// a bed for animals, now.</exception>
    /// <exception cref="KilnUnavailableException"><c>animals.write</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update.</exception>
    [TickThreadOnly, RequiresCapability(WriteCapability)]
    public static Task<AnimalResult> AssignBed(EntityId animal, EntityId bed)
    {
        const string api = "Animals.AssignBed";
        var (g, l) = AnimalCaps.UseWrite(api);
        var a = AnimalReads.Animal(g, l, animal) ?? throw NotAnimal(api, animal);
        var b = (bed.IsNone ? null : AnimalReads.Target(g, l, bed)) is { IsBed: true } t ? t
            : throw new ArgumentException($"{api}: {bed} is not a bed for animals", nameof(bed));
        var old = a.Bed.Value;
        var drop = old != 0 && old != bed.Value ? new HashSet<uint> { old } : new HashSet<uint>();
        var writes = new List<Task<WorldWriteResult>>
        {
            g.Edit(animal, AnimalComponents.Common, l.CommonSize, c => l.SetLinks(c, setBed: true, bed.Value, drop)),
            g.Edit(bed, AnimalComponents.Target, l.TargetSize, c => l.SetOccupant(c, null, animal.Value)),
        };
        if (old != 0 && old != bed.Value && g.Has(new EntityId(old), AnimalComponents.Target))
            writes.Add(g.Edit(new EntityId(old), AnimalComponents.Target, l.TargetSize, c => l.SetOccupant(c, animal.Value, 0)));
        var displaced = EntityId.None;
        if (!b.Occupant.IsNone && b.Occupant != animal && g.Has(b.Occupant, AnimalComponents.Common))
        {
            displaced = b.Occupant;
            writes.Add(g.Edit(displaced, AnimalComponents.Common, l.CommonSize, c => l.LoseBed(c, bed.Value)));
        }
        return AnimalResults.Gather(animal, bed, displaced, writes);
    }

    /// <summary>Takes the animal's bed from it (both ends). The game looks for a bed again on its own (within seconds when
    /// it is not asleep) and may give it the same one: to keep it bedless, keep it so yourself.</summary>
    /// <param name="animal">A tamed animal or pet.</param>
    /// <returns>The answer, after the game took the writes (<see cref="WorldWriteStatus.Unchanged"/> writes when it had
    /// no bed).</returns>
    /// <exception cref="ArgumentException"><paramref name="animal"/> is not a tamed animal now.</exception>
    /// <exception cref="KilnUnavailableException"><c>animals.write</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update.</exception>
    [TickThreadOnly, RequiresCapability(WriteCapability)]
    public static Task<AnimalResult> UnassignBed(EntityId animal)
    {
        const string api = "Animals.UnassignBed";
        var (g, l) = AnimalCaps.UseWrite(api);
        var a = AnimalReads.Animal(g, l, animal) ?? throw NotAnimal(api, animal);
        var bed = a.Bed.Value;
        var drop = bed != 0 ? new HashSet<uint> { bed } : new HashSet<uint>();
        var writes = new List<Task<WorldWriteResult>>
        {
            g.Edit(animal, AnimalComponents.Common, l.CommonSize, c => l.SetLinks(c, setBed: true, 0, drop)),
        };
        if (bed != 0 && g.Has(a.Bed, AnimalComponents.Target))
            writes.Add(g.Edit(a.Bed, AnimalComponents.Target, l.TargetSize, c => l.SetOccupant(c, animal.Value, 0)));
        return AnimalResults.Gather(animal, EntityId.None, EntityId.None, writes);
    }

    /// <summary>Makes <paramref name="home"/> the animal's home and leaves it where it stands. Its home is where the game
    /// put it (where a player placed it, or tamed it), saved with the world: it roams around it, and its searches for
    /// beds and feeders look within <see cref="AnimalInfo.BedRadius"/> and <see cref="AnimalInfo.SearchRadius"/> of it.
    /// Putting an animal down makes the place its home; this does that part of it alone.</summary>
    /// <param name="animal">A tamed animal or pet.</param>
    /// <param name="home">A place in the world, on the ground.</param>
    /// <returns>The answer, after the game took the write.</returns>
    /// <exception cref="ArgumentException"><paramref name="animal"/> is not a tamed animal now; <paramref name="home"/>
    /// is not a finite place, is outside the world (10240 m east and south, 2560 m up, with 512 m to spare), or is
    /// (0, 0, 0) (the game's "no home").</exception>
    /// <exception cref="KilnUnavailableException"><c>animals.write</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update.</exception>
    [TickThreadOnly, RequiresCapability(WriteCapability)]
    public static Task<AnimalResult> SetHome(EntityId animal, WorldPosition home)
    {
        const string api = "Animals.SetHome";
        var at = AnimalReads.HomeOf(api, home);
        var (g, l) = AnimalCaps.UseWrite(api);
        _ = AnimalReads.Animal(g, l, animal) ?? throw NotAnimal(api, animal);
        return AnimalResults.Gather(animal, EntityId.None, EntityId.None,
            [g.Edit(animal, AnimalComponents.Saved, l.SavedSize, s => l.SetHome(s, at))]);
    }

    private static ArgumentException NotAnimal(string api, EntityId animal) =>
        new($"{api}: {animal} is not a tamed animal now", nameof(animal));
}

/// <summary>The game components Animals reads and writes (by the game's names; kiln.creatures declares the writes).</summary>
internal static class AnimalComponents
{
    internal const string Dynamic = "DynamicAnimal", Saved = "AnimalSaved", Common = "NpcCommon", Target = "DynamicAnimalTarget";
    internal const string AnimalTemplate = "Animal", TargetTemplate = "AnimalTarget", Tame = "IsTame", Baby = "BabyAnimal", Shelter = "DynamicShelter";
    internal const string UsedItem = "UsedItem";
    internal static readonly string[] Written = [Dynamic, Common, Target, Saved];
}

/// <summary>A change of a component's live bytes, run inside the game's step: it may touch only the bytes.</summary>
internal delegate void AnimalEdit(Span<byte> bytes);

/// <summary>What Animals asks of the game (GameAnimals in a game; a fake in the tests).</summary>
internal interface IAnimalGame
{
    /// <summary>The running build's layout, or null with the reason.</summary>
    AnimalLayout? Layout(out string why);
    /// <summary>kiln.creatures' declared writes are ready; else the reason.</summary>
    bool CanWrite(out string why);
    IReadOnlyList<EntityId> Find(string component);
    bool Has(EntityId entity, string component);
    byte[]? Read(EntityId entity, string component);
    byte[]? ReadTemplate(EntityId entity, string component);
    WorldPosition? Position(EntityId entity);
    /// <summary>Copies <paramref name="into"/>'s length of the component from <paramref name="offset"/>, in place (the
    /// watch's allocation-free reads); false when it has no such component or the bytes lie outside it.</summary>
    bool Peek(EntityId entity, string component, int offset, Span<byte> into);
    (Guid? Template, string? TemplateName, string DisplayName, DisplayNameSource Source) Names(EntityId entity);
    /// <summary>The first explicit item in the feeder template's collection, or <see cref="ItemId.None"/>
    /// when no slot names an item or the template cannot be read.</summary>
    ItemId FoodItem(Guid? template);
    /// <summary>A tracked write that runs <paramref name="edit"/> on the live component (at least <paramref name="size"/> bytes).</summary>
    Task<WorldWriteResult> Edit(EntityId entity, string component, int size, AnimalEdit edit);
}

/// <summary>The reads, over <see cref="IAnimalGame"/>.</summary>
internal static class AnimalReads
{
    internal static AnimalInfo? Animal(IAnimalGame g, AnimalLayout l, EntityId e)
    {
        if (e.IsNone || !g.Has(e, AnimalComponents.Tame) || g.Read(e, AnimalComponents.Dynamic) is not { } dyn || dyn.Length < l.DynSize)
            return null;
        var (template, name, display, source) = g.Names(e);
        // kiln#354: a placed farm animal or pet carries its own animal item in UsedItem; that item's game name names the
        // animal (gated on the item's debug name — a bow never names an arrow). Without one (a wild-tamed animal, an
        // itemless pet) the readable kind name answers; the template chain's derived helper text never names a tamed
        // animal. ReadAnimal applies that fallback — it is the one that has the kind.
        var animalItem = GameAnimals.AnimalItemName(g, e);
        return l.ReadAnimal(e, dyn, g.Read(e, AnimalComponents.Saved) ?? [], g.Read(e, AnimalComponents.Common) ?? [],
            g.ReadTemplate(e, AnimalComponents.AnimalTemplate) ?? [], g.Has(e, AnimalComponents.Baby), display, source, template, name, animalItem);
    }

    internal static AnimalTargetInfo? Target(IAnimalGame g, AnimalLayout l, EntityId e)
    {
        if (e.IsNone || g.Read(e, AnimalComponents.Target) is not { } dyn || dyn.Length < l.TargetSize) return null;
        if (g.ReadTemplate(e, AnimalComponents.TargetTemplate) is not { } tpl || tpl.Length < l.TargetTplSize) return null;
        var (template, name, display, source) = g.Names(e);
        // a bed or a feeder is a placed prop by definition: the item that placed it names it, ungated (kiln#303);
        // with none, or nothing naming its item, the template chain above answers
        if (GameAnimals.PlacedItemName(g, e) is { } placed) (display, source) = (placed.Name, placed.Source);
        return l.ReadTarget(e, dyn, tpl, g.Read(e, AnimalComponents.Shelter) ?? [], g.Position(e), display, source, template, name,
            AnimalLayout.U8(tpl, l.IsFood) != 0 ? g.FoodItem(template) : ItemId.None);
    }

    /// <summary>Every bed and feeder now, with the animal linked to it (0: none).</summary>
    internal static Dictionary<uint, uint> Occupants(IAnimalGame g, AnimalLayout l)
    {
        var map = new Dictionary<uint, uint>();
        foreach (var e in g.Find(AnimalComponents.Target))
            if (g.Read(e, AnimalComponents.Target) is { } b) map[e.Value] = AnimalLayout.U32(b, l.Occupant);
        return map;
    }

    // The world is 10240 x 2560 x 10240 m from (0, 0, 0) (Villagers.SetHome's bounds, docs/re/map.md).
    private const double WorldSize = 10240, WorldHeight = 2560, WorldMargin = 512;

    internal static Vector3 HomeOf(string api, WorldPosition home)
    {
        if (!double.IsFinite(home.X) || !double.IsFinite(home.Y) || !double.IsFinite(home.Z))
            throw new ArgumentException($"{api}: {home} is not a place", nameof(home));
        if (home.X < -WorldMargin || home.X > WorldSize + WorldMargin || home.Z < -WorldMargin || home.Z > WorldSize + WorldMargin ||
            home.Y < -WorldMargin || home.Y > WorldHeight + WorldMargin)
            throw new ArgumentException($"{api}: {home} is outside the world (0 to {WorldSize} m east and south, " +
                                        $"0 to {WorldHeight} m up, {WorldMargin} m to spare)", nameof(home));
        var at = new Vector3((float)home.X, (float)home.Y, (float)home.Z);
        if (at == Vector3.Zero) throw new ArgumentException($"{api}: (0, 0, 0) is the game's \"no home\"", nameof(home));
        return at;
    }
}

/// <summary>The writes' answers gathered into one <see cref="AnimalResult"/>.</summary>
internal static class AnimalResults
{
    /// <summary>A write's answer made here (the tests' fake game answers with it).</summary>
    internal static WorldWriteResult Write(EntityId entity, string component, WorldWriteStatus status, string? reason = null) =>
        new() { Entity = entity, Component = component, Status = status, Reason = reason };

    internal static Task<AnimalResult> Gather(EntityId animal, EntityId bed, EntityId displaced, List<Task<WorldWriteResult>> writes) =>
        Task.WhenAll(writes).ContinueWith(t =>
        {
            if (t.IsFaulted || t.IsCanceled)
                return new AnimalResult
                {
                    Ok = false, Animal = animal, Bed = bed, Displaced = displaced,
                    Reason = t.Exception?.GetBaseException().Message ?? "a write was cancelled",
                };
            var results = t.Result;
            var bad = results.FirstOrDefault(r => !r.Ok);
            return new AnimalResult
            {
                Ok = bad is null, Animal = animal, Bed = bed, Displaced = displaced, Writes = results,
                Reason = bad is null ? null : $"{bad.Component} of {bad.Entity}: {bad.Reason ?? bad.Status.ToString()}",
            };
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}

/// <summary>The capability rows of Animals and the checks every call starts with.</summary>
internal static class AnimalCaps
{
    /// <summary>The game side (tests replace it).</summary>
    internal static IAnimalGame Game = new GameAnimals();

    private static string _readWhy = "", _writeWhy = "";

    /// <summary>Reports <c>animals.read</c> and <c>animals.write</c> as they are now.</summary>
    internal static (bool Read, bool Write) Report()
    {
        var l = Game.Layout(out var why);
        _readWhy = l is null ? why : "";
        var canWrite = false;
        if (l is null) _writeWhy = $"needs {Animals.ReadCapability}: {why}";
        else if (!(canWrite = Game.CanWrite(out var w))) _writeWhy = w;
        else _writeWhy = "";
        Row(Animals.ReadCapability, l is not null, _readWhy);
        Row(Animals.WriteCapability, canWrite, _writeWhy);
        return (l is not null, canWrite);
    }

    private static void Row(string name, bool on, string why)
    {
        if (on) ServiceCaps.Report(name, CapabilityState.Available);
        else ServiceCaps.Report(name, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, why);
    }

    internal static (IAnimalGame Game, AnimalLayout Layout) UseRead(string api)
    {
        Services.RequireTickThread(api);
        var g = Game;
        if (g.Layout(out var why) is not { } l)
        {
            Report();
            throw CreaturesCaps.Off(Animals.ReadCapability, why);
        }
        return (g, l);
    }

    internal static (IAnimalGame Game, AnimalLayout Layout) UseWrite(string api)
    {
        var (g, l) = UseRead(api);
        if (!g.CanWrite(out var why))
        {
            Report();
            throw CreaturesCaps.Off(Animals.WriteCapability, why);
        }
        return (g, l);
    }
}

/// <summary>The game side of Animals: kiln.world's reads and tracked writes, kiln.types' layout, kiln.spawn's names.</summary>
internal sealed unsafe class GameAnimals : IAnimalGame
{
    private const string Who = CreaturesNative.Name;
    private AnimalLayout? _layout;
    private string _layoutWhy = "";
    private bool _resolved;

    public AnimalLayout? Layout(out string why)
    {
        if (!_resolved)
        {
            if (!GameTypes.Available)
            {
                why = "kiln.types is not running: the tamed animals' layout comes from the game's reflection";
                return null;  // asked again later: kiln.types may come up after the first ask
            }
            _layout = AnimalLayout.Resolve(GameTypes.Find, out _layoutWhy);
            _resolved = true;  // kiln.types reads the game's type table once and never replaces it
        }
        why = _layoutWhy;
        return _layout;
    }

    public bool CanWrite(out string why)
    {
        if (!Capabilities.Is(World.TrackedWritesCapability))
        {
            why = $"needs {World.TrackedWritesCapability}: {Capabilities.Why(World.TrackedWritesCapability)}";
            return false;
        }
        foreach (var c in AnimalComponents.Written)
        {
            var info = WorldWrites.Info(c, Who);
            if (info.State is not (WorldWriteState.Ready or WorldWriteState.Pending))
            {
                why = $"kiln.creatures did not declare its writes of {c} ({info.State}): kiln.creatures of 0.2.0-dev.32.37 or later declares them at start";
                return false;
            }
        }
        why = "";
        return true;
    }

    public IReadOnlyList<EntityId> Find(string component) => World.Find(component);

    public bool Has(EntityId entity, string component) => World.Has(entity, component);

    public byte[]? Read(EntityId entity, string component) => World.ReadBytes(entity, component);

    public byte[]? ReadTemplate(EntityId entity, string component) => World.ReadTemplateBytes(entity, component);

    public WorldPosition? Position(EntityId entity) => World.TryGetPosition(entity, out var p) ? p : null;

    public bool Peek(EntityId entity, string component, int offset, Span<byte> into) => World.TryReadAt(entity, component, offset, into);

    public (Guid? Template, string? TemplateName, string DisplayName, DisplayNameSource Source) Names(EntityId entity)
    {
        EntityInfo? info = null;
        try { info = Spawn.Inspect(entity); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            // kiln.spawn is off: named from the entity id below
        }
        // Always resolve through the template chain here so AnimalInfo (a tamed animal) is never named by a placing
        // item even under an unrecognized or custom family (kiln#303). AnimalReads.Target runs PlacedItemName ungated
        // once for beds and feeders, which are placed props by definition.
        if (info is not null)
        {
            var templateOnly = info.ItemId == 0 ? info : info with { ItemId = 0 };
            if (templateOnly.DisplayNameSource != DisplayNameSource.Derived)
                return (templateOnly.Template, templateOnly.TemplateName, templateOnly.DisplayName, templateOnly.DisplayNameSource);
        }
        // the creature catalog names the animals the game data does not (it falls back to a name made from the template's)
        var (name, source) = Creatures.NameOf(info?.Template ?? Guid.Empty, info?.TemplateName, entity);
        return (info?.Template, info?.TemplateName, name, source);
    }

    public ItemId FoodItem(Guid? template) => template is { } t && t != Guid.Empty ? FoodItemOf(t) : ItemId.None;

    // Store just the layout. A loaded scalar write can change an item id in place. A replacement or
    // removal changes which copy is served, and a hosted world can change without a ServiceTick reset.
    // Bound the cache even if mods keep adding templates in one world (stock has ten feeders).
    internal const int MaxFoodTemplates = 1024;
    private static readonly Dictionary<Guid, (ResourceId Id, nuint Copy, int Length, FoodSlots Slots)> FoodByTemplate = [];
    private static (long Session, int Generation) _foodWorld;

    internal static ItemId FoodItemOf(Guid template)
    {
        try
        {
            lock (FoodByTemplate)
            {
                var world = (Lifecycle.ServerSession, ServiceTick.Generation);
                if (_foodWorld != world)
                {
                    FoodByTemplate.Clear();
                    _foodWorld = world;
                }
                if (!ReflectedResources.Available) return ItemId.None;
                if (FoodByTemplate.TryGetValue(template, out var cached))
                {
                    var current = ResourceStore.ResidentView(cached.Id, out var address);
                    if (address == cached.Copy && current.Length == cached.Length) return cached.Slots.FirstItem(current);
                    FoodByTemplate.Remove(template);
                }
                if (ReflectedResources.Get(template, "keen::ecs::TemplateResource") is not { } resource) return ItemId.None;
                // Walk the same view that supplies the identity. Two address checks around a separate read
                // can both see the original while that read sees a temporary override.
                var bytes = ResourceStore.ResidentView(resource.Id, out var copy);
                if (bytes.IsEmpty) bytes = resource.Bytes; // older table: one snapshot, no caching
                var slots = LocateFoodSlots(bytes, resource.Type);
                if (copy != 0 && FoodByTemplate.Count < MaxFoodTemplates)
                    FoodByTemplate[template] = (resource.Id, copy, bytes.Length, slots);
                return slots.FirstItem(bytes);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or KeyNotFoundException or InvalidCastException
                                      or FormatException or OverflowException or InvalidOperationException or NotSupportedException)
        {
            return ItemId.None;  // no such resource on this build, or a path it does not have
        }
    }

    private readonly record struct FoodSlots(int Offset, int Stride, int Count)
    {
        public ItemId FirstItem(ReadOnlySpan<byte> bytes)
        {
            for (var i = 0; i < Count; i++)
            {
                var item = AnimalLayout.U32(bytes, Offset + i * Stride);
                if (item != 0) return new ItemId(item);
            }
            return ItemId.None;
        }
    }

    // Both arrays extend beyond the component bytes kiln.world copies. LocateList validates each full
    // array against this template. Only an empty or absent collection can cache an empty layout.
    private static FoodSlots LocateFoodSlots(ReadOnlySpan<byte> bytes, GameType root)
    {
        var components = ResourceLayout.LocateList(bytes, root, "components");
        if (components.ElementType.Kind != GameTypeKind.BlobVariant || components.Stride < sizeof(uint) ||
            GameTypes.Find("keen::ecs::ItemCollectionComponent") is not { } collection)
            throw new InvalidDataException("Cannot identify the template's item collection");
        for (var i = 0; i < components.Count; i++)
        {
            // Only resolve the collection variant. Other components may be unknown to this build.
            if (AnimalLayout.U32(bytes, (int)components.Start + i * components.Stride) != collection.Hash) continue;
            var slots = ResourceLayout.LocateList(bytes, root, $"components[{i}].slots");
            if (slots.Count == 0) return default;
            var first = (int)slots.Start;
            var item = ResourceLayout.Locate(bytes.Slice(first, slots.Stride), slots.ElementType, "itemId");
            if (item.Type.Kind != GameTypeKind.U32 || item.Type.Size != sizeof(uint))
                throw new InvalidDataException("Expected a 32-bit item id in a collection slot");
            return new FoodSlots(first + item.Offset, slots.Stride, slots.Count);
        }
        return default;
    }

    /// <summary>The name of a placed prop's placing item: the game's text of the item on a game client, its English
    /// catalog name on a server; null when the entity has no UsedItem or nothing names its item (the caller's next
    /// source answers). AnimalReads.Target runs it ungated — a bed or a feeder is a placed prop by definition
    /// (kiln#303); a tamed animal is never named by one. Any thread the caller is on (g.Read).</summary>
    internal static (string Name, DisplayNameSource Source)? PlacedItemName(IAnimalGame g, EntityId entity)
    {
        if (g.Read(entity, AnimalComponents.UsedItem) is not { Length: >= 4 } used) return null;
        var item = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(used);
        if (item is 0 or uint.MaxValue) return null;
        var (name, source) = DisplayNames.Item(item, null);
        return source == DisplayNameSource.Derived || DisplayNames.Clean(name) is not { } clean ? null : (clean, source);
    }

    /// <summary>The name of a tamed animal's own animal item (kiln#354): the game's text of the item on a game client, its
    /// English catalog name on a server; null when the animal has no UsedItem, its item is not an animal item, or nothing
    /// names that item. The gate (James' decision on kiln#354): only an item whose debug name in the catalog Kiln ships
    /// starts with <c>Animal_Farming_</c>, <c>Animal_Pet_</c> or <c>Animal_Baby_</c> names a tamed animal — a bow never
    /// names an arrow (kiln#303's worry). The carried <see cref="ItemId"/> lets <see cref="AnimalInfo.DisplayNameIn"/>
    /// name the animal in another language. Any thread the caller is on (g.Read).</summary>
    internal static (string Name, DisplayNameSource Source, ItemId Item)? AnimalItemName(IAnimalGame g, EntityId entity)
    {
        if (g.Read(entity, AnimalComponents.UsedItem) is not { Length: >= 4 } used) return null;
        var item = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(used);
        if (item is 0 or uint.MaxValue) return null;
        if (DisplayNames.ItemDebugName(item) is not { } debug || !IsAnimalItem(debug)) return null;
        var (name, source) = DisplayNames.Item(item, debug);
        return source == DisplayNameSource.Derived || DisplayNames.Clean(name) is not { } clean ? null : (clean, source, new ItemId(item));
    }

    // The debug names of the items that are animals themselves: the game files farm animals, pets and babies under these
    // (items.tsv: Animal_Farming_Goat "Common Goat", Animal_Pet_Cat_02_Striped "Tyger", Animal_Baby_Goat "Baby Common
    // Goat"). Any other item — a bow, a trough, a prop — never names a tamed animal (kiln#354, kiln#303).
    private static bool IsAnimalItem(string debugName) =>
        debugName.StartsWith("Animal_Farming_", StringComparison.Ordinal) ||
        debugName.StartsWith("Animal_Pet_", StringComparison.Ordinal) ||
        debugName.StartsWith("Animal_Baby_", StringComparison.Ordinal);

    public Task<WorldWriteResult> Edit(EntityId entity, string component, int size, AnimalEdit edit)
    {
        var t = WorldWrites.Use("Animals", entity);
        return WorldWrites.Submit(t, entity, component, 0, default, whole: true, change: (data, n) =>
        {
            if (n < (uint)size) return false;  // another layout on this build: leave the component alone
            edit(new Span<byte>(data, (int)n));
            return true;
        }, who: Who);
    }
}
