// SPDX-License-Identifier: MIT
// Animals (since 0.2.0-dev.32.37, kiln#257) over a fake game: the reads of a tamed animal's needs, feeders, bed and home,
// and the writes (Reset, AssignBed, UnassignBed, SetHome) as edits of the live component bytes, applied at the fake's
// step the way kiln.world's tracked writes apply them inside the game's step. The layout is server 27235125's reflection
// (docs/re/creatures.md "Tamed animals"); in a game it comes from kiln.types.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

/// <summary>A world of tamed animals and their beds and feeders, as component bytes. Writes wait for <see cref="Step"/>.</summary>
internal sealed class FakeAnimalGame : IAnimalGame
{
    public AnimalLayout? LayoutValue = AnimalsTests.L;
    public string LayoutWhy = "";
    public bool Writable = true;
    public readonly Dictionary<(uint, string), byte[]> Components = new();
    public readonly Dictionary<(uint, string), byte[]> Templates = new();
    public readonly Dictionary<uint, WorldPosition> Positions = new();
    /// <summary>The template GUID each entity's <see cref="Names"/> reports (none: null, as before).</summary>
    public readonly Dictionary<uint, Guid> TemplateOf = new();
    /// <summary>The item a template's collection lists (the game's feeder-to-feed link); a template not here lists none.</summary>
    public readonly Dictionary<Guid, ItemId> FoodItems = new();
    public readonly List<(EntityId Entity, string Component)> Edits = new();
    private readonly List<(EntityId Entity, string Component, int Size, AnimalEdit Edit, TaskCompletionSource<WorldWriteResult> Done)> _pending = new();

    public AnimalLayout? Layout(out string why) { why = LayoutWhy; return LayoutValue; }
    public bool CanWrite(out string why) { why = Writable ? "" : "not declared"; return Writable; }

    public IReadOnlyList<EntityId> Find(string component) =>
        Components.Keys.Where(k => k.Item2 == component).Select(k => new EntityId(k.Item1)).OrderBy(e => e.Value).ToList();

    public bool Has(EntityId entity, string component) => Components.ContainsKey((entity.Value, component));
    public byte[]? Read(EntityId entity, string component) => Components.TryGetValue((entity.Value, component), out var b) ? (byte[])b.Clone() : null;
    public byte[]? ReadTemplate(EntityId entity, string component) => Templates.TryGetValue((entity.Value, component), out var b) ? (byte[])b.Clone() : null;
    public WorldPosition? Position(EntityId entity) => Positions.TryGetValue(entity.Value, out var p) ? p : null;

    public bool Peek(EntityId entity, string component, int offset, Span<byte> into)
    {
        if (!Components.TryGetValue((entity.Value, component), out var b) || offset < 0 || offset + into.Length > b.Length) return false;
        b.AsSpan(offset, into.Length).CopyTo(into);
        return true;
    }

    /// <summary>The queries the game's food program cancelled (its range and path query cancels), in order.</summary>
    public readonly List<uint> Cancelled = new();
    /// <summary>The game's food program runs at <see cref="GameStep"/> (off: it never takes a cancel).</summary>
    public bool FoodProgram = true;
    private uint _nextQuery = 5000;

    /// <summary>The game's animal_food_consumption over every DynamicAnimal (docs/re/creatures.md 20): a Canceled query
    /// with an id is cancelled (the id recorded) and cleared, the food status goes idle; a WaitForResult food search
    /// without an id asks a new range query.</summary>
    public void GameStep()
    {
        if (!FoodProgram) return;
        var l = AnimalsTests.L;
        foreach (var ((id, c), dyn) in Components)
        {
            if (c != AnimalComponents.Dynamic) continue;
            if (dyn[l.FoodQueryStatus] == AnimalLayout.QueryCancel)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(dyn.AsSpan(l.FoodQueryId)) is var q and not 0) Cancelled.Add(q);
                Put(dyn, l.FoodQueryId, 0);
                dyn[l.FoodQueryStatus] = AnimalLayout.QueryIdle;
            }
            else if (dyn[l.FoodQueryStatus] == AnimalLayout.QueryWait && BinaryPrimitives.ReadUInt32LittleEndian(dyn.AsSpan(l.FoodQueryId)) == 0)
                Put(dyn, l.FoodQueryId, ++_nextQuery);
            if (dyn[l.PathQueryStatus] == AnimalLayout.QueryCancel && BinaryPrimitives.ReadUInt32LittleEndian(dyn.AsSpan(l.PathQueryId)) is var pq and not 0)
            {
                Cancelled.Add(pq);
                Put(dyn, l.PathQueryId, 0);  // the path status stays Canceled (a resting state)
            }
        }
    }

    public (Guid? Template, string? TemplateName, string DisplayName, DisplayNameSource Source) Names(EntityId entity) =>
        (TemplateOf.TryGetValue(entity.Value, out var t) ? t : null, $"Animal_{entity.Value}", $"Animal {entity.Value}", DisplayNameSource.Derived);

    public ItemId FoodItem(Guid? template) => template is { } t && FoodItems.TryGetValue(t, out var f) ? f : ItemId.None;

    public Task<WorldWriteResult> Edit(EntityId entity, string component, int size, AnimalEdit edit)
    {
        var done = new TaskCompletionSource<WorldWriteResult>();
        _pending.Add((entity, component, size, edit, done));
        Edits.Add((entity, component));
        return done.Task;
    }

    /// <summary>The game's step: the waiting writes run on the live bytes, in the order they were asked.</summary>
    public void Step()
    {
        foreach (var (e, c, size, edit, done) in _pending)
        {
            if (!Components.TryGetValue((e.Value, c), out var bytes))
            {
                done.SetResult(AnimalResults.Write(e, c, WorldWriteStatus.NoComponent, "no such component"));
                continue;
            }
            var before = (byte[])bytes.Clone();
            Assert.True(bytes.Length >= size);
            edit(bytes);
            done.SetResult(AnimalResults.Write(e, c, before.AsSpan().SequenceEqual(bytes) ? WorldWriteStatus.Unchanged : WorldWriteStatus.Written));
        }
        _pending.Clear();
    }

    // ---- building the world ----

    public EntityId Animal(uint id, int kind = 11, uint bed = 0, uint target = 0, byte needs = 0, uint[]? feeders = null,
        byte state = 3, bool tame = true, (float, float, float)? home = null)
    {
        var l = AnimalsTests.L;
        var dyn = new byte[l.DynSize];
        dyn[l.State] = state;
        for (var i = 0; i < (feeders?.Length ?? 0); i++) Put(dyn, l.FoodTargets + 4 * i, feeders![i]);
        Components[(id, AnimalComponents.Dynamic)] = dyn;
        var saved = new byte[l.SavedSize];
        saved[l.Needs] = needs;
        if (home is { } h)
        {
            BinaryPrimitives.WriteSingleLittleEndian(saved.AsSpan(l.Home), h.Item1);
            BinaryPrimitives.WriteSingleLittleEndian(saved.AsSpan(l.Home + 4), h.Item2);
            BinaryPrimitives.WriteSingleLittleEndian(saved.AsSpan(l.Home + 8), h.Item3);
        }
        Components[(id, AnimalComponents.Saved)] = saved;
        var common = new byte[l.CommonSize];
        Put(common, l.BedId, bed);
        Put(common, l.TargetId, target);
        Put(common, l.CommonQueryId, 900 + id);   // a bed or target search's query that never answered
        Put(common, l.PreviousTargetId, bed);     // the last target a search found (the next search skips it)
        Components[(id, AnimalComponents.Common)] = common;
        if (tame) Components[(id, AnimalComponents.Tame)] = [1];
        var tpl = new byte[l.AnimalTplSize];
        tpl[l.Type] = (byte)kind;
        BinaryPrimitives.WriteSingleLittleEndian(tpl.AsSpan(l.TargetRadius), 20f);
        BinaryPrimitives.WriteSingleLittleEndian(tpl.AsSpan(l.BedRadius), 50f);
        Templates[(id, AnimalComponents.AnimalTemplate)] = tpl;
        return new EntityId(id);
    }

    public EntityId Target(uint id, bool bed, uint occupant = 0, ushort kinds = 0, bool available = true)
    {
        var l = AnimalsTests.L;
        var dyn = new byte[l.TargetSize];
        dyn[l.Available] = (byte)(available ? 1 : 0);
        Put(dyn, l.Occupant, occupant);
        Components[(id, AnimalComponents.Target)] = dyn;
        var tpl = new byte[l.TargetTplSize];
        tpl[l.IsBed] = (byte)(bed ? 1 : 0);
        tpl[l.IsFood] = (byte)(bed ? 0 : 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tpl.AsSpan(l.Kinds), kinds);
        Templates[(id, AnimalComponents.TargetTemplate)] = tpl;
        Positions[id] = new WorldPosition(id, 10, 10);
        return new EntityId(id);
    }

    public uint U32(uint id, string component, int at) => BinaryPrimitives.ReadUInt32LittleEndian(Components[(id, component)].AsSpan(at));
    public static void Put(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
}

[Collection("Animals")]
public sealed class AnimalsTests : IDisposable
{
    /// <summary>Server 27235125's layout (its reflection; the client type dump of 5d9ef2f1 has the same offsets).</summary>
    internal static readonly AnimalLayout L = new()
    {
        DynSize = 240, State = 0, FoodTargets = 96, FoodTargetCount = 8, FoodQueryStatus = 128, FoodQueryId = 132,
        PathQueryStatus = 136, PathQueryId = 140, PathIndex = 144, Unreachable = 152, UnreachableCount = 4, UnreachableStride = 16,
        BedSearched = 216, NextBedSearch = 224,
        SavedSize = 56, Home = 0, WillEat = 32, Needs = 48,
        CommonSize = 1688, CommonQueryId = 56, TargetId = 64, BedId = 72, PreviousTargetId = 76,
        TargetSize = 8, Available = 0, Occupant = 4,
        TargetTplSize = 48, IsBed = 0, IsFood = 1, Kinds = 4,
        AnimalTplSize = 656, Type = 188, TargetRadius = 304, BedRadius = 308,
        ShelterSize = 20, Sheltered = 13, ShelterSet = 14,
        StateNames = ["Invalid", "Init", "Start", "Idle", "Roam", "Sitting", "Sleep", "Wakeup", "Eating", "Interested", "GreetPlayer",
            "AvoidBuildingCursor", "AvoidWater", "DrinkWater", "SwimInPlace", "FinishTask"],
        KindNames = ["None", "Fish", "FarmAnimal", "Bunny", "Catdeer", "Goat", "SandDigger", "Turkey", "Yak", "Capybara", "Pet", "Cat", "Dog", "Panda"],
        ShelterBit = 0, SleepBit = 1, FoodBit = 2,
    };

    private sealed class TickBackend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private readonly IKilnBackend _backend = Backend.Current;
    private readonly IAnimalGame _was = AnimalCaps.Game;
    private readonly FakeAnimalGame _g = new();

    public AnimalsTests()
    {
        Backend.Current = new TickBackend();
        AnimalCaps.Game = _g;
        AnimalRuntime.Clear();
    }

    public void Dispose()
    {
        AnimalRuntime.Clear();
        AnimalRuntime.NowMs = static () => Environment.TickCount64;
        AnimalCaps.Game = _was;
        Backend.Current = _backend;
    }

    private T Done<T>(Task<T> t)
    {
        Assert.False(t.IsCompleted);  // answered after the game's step, never at the call
        _g.Step();
        Assert.True(t.IsCompleted);
        return t.Result;
    }

    /// <summary>One server step: Kiln's writes, the game's food program, then Kiln's service tick (Animals' pump).</summary>
    private void Tick()
    {
        _g.Step();
        _g.GameStep();
        AnimalRuntime.Pump();
    }

    /// <summary>Steps until <paramref name="t"/> is answered (a Reset takes a few steps); <paramref name="check"/> runs
    /// after each.</summary>
    private T Run<T>(Task<T> t, Action? check = null, int max = 20)
    {
        Assert.False(t.IsCompleted);
        for (var i = 0; i < max && !t.IsCompleted; i++)
        {
            Tick();
            check?.Invoke();
        }
        Assert.True(t.IsCompleted, "not answered after " + max + " steps");
        return t.Result;
    }

    // ---- reads ----

    [Fact]
    public void A_cat_reads_with_its_needs_feeders_bed_and_home()
    {
        _g.Animal(10, kind: 11, bed: 201, target: 201, needs: 0b101, feeders: [101, 0, 102], state: 6, home: (100, 20, 300));
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        FakeAnimalGame.Put(dyn, L.Unreachable + 16, 202);
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        _g.Components[(10, AnimalComponents.Saved)][L.WillEat] = 1;
        _g.Components[(10, AnimalComponents.Baby)] = new byte[40];

        var a = Animals.Find(new EntityId(10))!;
        Assert.Equal(AnimalKind.Cat, a.Kind);
        Assert.Equal("Cat", a.KindName);
        Assert.True(a.IsPet);
        Assert.True(a.Baby);
        Assert.Equal(AnimalState.Sleep, a.State);
        Assert.Equal(AnimalNeeds.Shelter | AnimalNeeds.Food, a.Needs);
        Assert.True(a.Hungry);
        Assert.False(a.Sheltered);
        Assert.True(a.MealDue);
        Assert.Equal([new EntityId(101), new EntityId(102)], a.Feeders);
        Assert.Equal(AnimalSearch.Running, a.FeederSearch);
        Assert.Equal(new EntityId(201), a.Bed);
        Assert.True(a.HasBed);
        Assert.Equal([new EntityId(202)], a.UnreachableBeds);
        Assert.Equal(new EntityId(201), a.Target);
        Assert.Equal(new WorldPosition(100, 20, 300), a.Home);
        Assert.Equal(50f, a.BedRadius);
        Assert.Equal(20f, a.SearchRadius);
        Assert.Equal("Cat", a.DisplayName);   // kiln#354: no animal item, so the readable kind name answers (was the template chain's "Animal 10")
        Assert.Equal(DisplayNameSource.Derived, a.DisplayNameSource);
        Assert.Equal(ItemId.None, a.Item);
    }

    [Fact]
    public void A_content_goat_without_a_bed_or_home_reads_so()
    {
        _g.Animal(11, kind: 5);
        var a = Animals.Find(new EntityId(11))!;
        Assert.Equal(AnimalKind.Goat, a.Kind);
        Assert.False(a.IsPet);
        Assert.Equal(AnimalNeeds.None, a.Needs);
        Assert.False(a.Hungry);
        Assert.True(a.Sheltered);
        Assert.False(a.HasBed);
        Assert.Empty(a.Feeders);
        Assert.Equal(AnimalSearch.Idle, a.FeederSearch);
        Assert.Null(a.Home);  // (0, 0, 0) is the game's "none"
    }

    [Fact]
    public void An_itemless_sand_digger_keeps_its_kind_and_has_a_readable_name()
    {
        var animal = _g.Animal(12, kind: 6);
        var a = Animals.Find(animal)!;
        Assert.Equal(AnimalKind.SandDigger, a.Kind);
        Assert.Equal("Sand Digger", a.KindName);
        Assert.Equal(a.KindName, a.DisplayName);
        Assert.Equal(a.KindName, a.DisplayNameIn("de-de"));
    }

    [Fact]
    public void A_kind_or_state_this_Kiln_has_no_name_for_reads_unknown()
    {
        _g.Animal(12, kind: 14, state: 40);
        var a = Animals.Find(new EntityId(12))!;
        Assert.Equal(AnimalKind.Unknown, a.Kind);
        Assert.Equal("", a.KindName);
        Assert.True(a.IsPet);  // the game's rule: every kind above 9
        Assert.Equal(AnimalState.Unknown, a.State);
    }

    [Fact]
    public void Wild_animals_and_other_entities_are_not_tamed_animals()
    {
        _g.Animal(13, tame: false);
        _g.Animal(14);
        Assert.Null(Animals.Find(new EntityId(13)));
        Assert.Null(Animals.Find(new EntityId(99)));
        Assert.Null(Animals.Find(EntityId.None));
        Assert.Equal([new EntityId(14)], Animals.List().Select(a => a.Entity));
    }

    [Fact]
    public void Beds_and_feeders_read_with_their_kinds_and_occupant()
    {
        _g.Target(201, bed: true, occupant: 10, kinds: 1 << 10);
        _g.Target(101, bed: false, kinds: (1 << 5) | (1 << 3), available: false);
        _g.Components[(201, AnimalComponents.Shelter)] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0];

        var bed = Animals.Target(new EntityId(201))!;
        Assert.True(bed.IsBed);
        Assert.False(bed.IsFood);
        Assert.Equal([AnimalKind.Pet], bed.Kinds);
        Assert.True(bed.Available);
        Assert.Equal(new EntityId(10), bed.Occupant);
        Assert.True(bed.Sheltered);
        Assert.Equal(new WorldPosition(201, 10, 10), bed.Position);

        var feeder = Animals.Target(new EntityId(101))!;
        Assert.True(feeder.IsFood);
        Assert.Equal([AnimalKind.Bunny, AnimalKind.Goat], feeder.Kinds);
        Assert.False(feeder.Available);
        Assert.True(feeder.Occupant.IsNone);
        Assert.Null(feeder.Sheltered);  // no shelter check

        Assert.Equal(2, Animals.Targets().Count);
        Assert.Null(Animals.Target(new EntityId(10)));
    }

    [Fact]
    public void A_feeder_reads_the_item_its_template_takes_and_a_bed_reads_none()
    {
        var feederTpl = Guid.Parse("93bb4e7a-1cd3-40d6-be15-494276398c1f");   // the game's cat feeder
        var bedTpl = Guid.NewGuid();
        _g.TemplateOf[101] = feederTpl;
        _g.TemplateOf[202] = bedTpl;
        _g.FoodItems[feederTpl] = new ItemId(1175242603);                     // Material_T2_Cat_Feeding
        _g.Target(101, bed: false, kinds: 1 << 11);                           // for cats
        _g.Target(202, bed: true, kinds: 1 << 11);

        var feeder = Animals.Target(new EntityId(101))!;
        Assert.True(feeder.IsFood);
        Assert.Equal(new ItemId(1175242603), feeder.FoodItem);
        Assert.False(feeder.FoodItem.IsNone);

        var bed = Animals.Target(new EntityId(202))!;
        Assert.True(bed.IsBed);
        Assert.Equal(ItemId.None, bed.FoodItem);                              // its template's collection lists none
        Assert.True(bed.FoodItem.IsNone);
    }

    [Fact]
    public void FoodItem_ignores_an_unrelated_collection_on_a_non_feeder()
    {
        var template = Guid.NewGuid();
        _g.FoodItems[template] = new ItemId(42);
        _g.TemplateOf[101] = _g.TemplateOf[202] = template;
        var feeder = _g.Target(101, bed: false);
        var bed = _g.Target(202, bed: true);

        Assert.Equal(ItemId.None, Animals.Target(bed)!.FoodItem);
        Assert.Equal(new ItemId(42), Animals.Target(feeder)!.FoodItem);
        Assert.Equal([new ItemId(42), ItemId.None], Animals.Targets().Select(t => t.FoodItem));
    }

    [Fact]
    public void A_target_without_a_template_or_a_listed_item_reads_no_food_item()
    {
        _g.Target(103, bed: false);                                           // no template at all
        Assert.Equal(ItemId.None, Animals.Target(new EntityId(103))!.FoodItem);

        _g.TemplateOf[104] = Guid.NewGuid();                                  // a template whose collection lists none
        _g.Target(104, bed: false);
        Assert.Equal(ItemId.None, Animals.Target(new EntityId(104))!.FoodItem);
    }

    [Theory]
    [InlineData(0, 11, true)]            // no kinds: every animal
    [InlineData(1 << 10, 11, true)]      // Pet: a cat
    [InlineData(1 << 10, 12, true)]      // Pet: a dog
    [InlineData(1 << 10, 5, false)]      // Pet: not a goat
    [InlineData(1 << 2, 5, true)]        // FarmAnimal: a goat
    [InlineData(1 << 2, 9, true)]        // FarmAnimal: a capybara
    [InlineData(1 << 2, 11, false)]      // FarmAnimal: not a cat
    [InlineData(1 << 5, 5, true)]        // Goat: a goat
    [InlineData(1 << 5, 8, false)]       // Goat: not a yak
    public void Fits_is_the_games_kinds_test(int mask, int kind, bool fits) => Assert.Equal(fits, AnimalLayout.Serves(mask, kind));

    // ---- Reset ----

    [Fact]
    public void Reset_lets_go_of_the_bed_and_feeders_and_restarts_the_searches()
    {
        var cat = _g.Animal(10, bed: 201, target: 201, feeders: [101]);
        _g.Target(201, bed: true, occupant: 10);
        _g.Target(101, bed: false, occupant: 10);
        _g.Target(203, bed: true, occupant: 11);
        _g.Animal(11, bed: 203);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        FakeAnimalGame.Put(dyn, L.Unreachable, 202);
        FakeAnimalGame.Put(dyn, L.Unreachable + 48, 204);
        dyn[L.BedSearched] = 1;
        dyn[L.NextBedSearch] = 0x7f;
        dyn[L.PathIndex] = 3;

        var r = Run(Animals.Reset(cat));

        Assert.True(r.Ok, r.Reason);
        Assert.Equal(cat, r.Animal);
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.BedId));
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.TargetId));
        Assert.Equal(0u, _g.U32(201, AnimalComponents.Target, L.Occupant));
        Assert.Equal(0u, _g.U32(101, AnimalComponents.Target, L.Occupant));
        Assert.Equal(11u, _g.U32(203, AnimalComponents.Target, L.Occupant));  // another animal's bed is not touched
        Assert.Equal(203u, _g.U32(11, AnimalComponents.Common, L.BedId));
        Assert.All(dyn.AsSpan(L.Unreachable, 64).ToArray(), b => Assert.Equal(0, b));
        Assert.Equal(0, dyn[L.BedSearched]);
        Assert.Equal(0, dyn[L.NextBedSearch]);
        // the bed search's query went to the game's own cancel, then the search forgot it and asks anew
        Assert.Equal([910u], _g.Cancelled);
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.CommonQueryId));
        Assert.Equal(911u, _g.U32(11, AnimalComponents.Common, L.CommonQueryId));  // another animal's search is not touched
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.PreviousTargetId));  // and may find its old bed again
        Assert.Equal(AnimalLayout.QueryWait, dyn[L.FoodQueryStatus]);  // a new feeder search
        Assert.Equal(AnimalLayout.QueryIdle, dyn[L.PathQueryStatus]);
        Assert.Equal(0, dyn[L.PathIndex]);
        Assert.Equal(101u, _g.U32(10, AnimalComponents.Dynamic, L.FoodTargets));  // the new search replaces them
        // DynamicAnimal, NpcCommon, the bed and the feeder; the hand-off; the search forgets the query; the new search
        Assert.Equal(7, r.Writes.Count);
        Assert.Equal(0, AnimalRuntime.Running);
    }

    [Fact]
    public void Reset_ends_a_running_feeder_search_the_games_own_way_then_hands_it_the_bed_search_query()
    {
        var cat = _g.Animal(10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.FoodQueryId, 77);
        dyn[L.PathQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.PathQueryId, 78);

        var t = Animals.Reset(cat);
        _g.Step();

        // status 3 with its id kept: the game cancels the query, clears the id and goes idle
        Assert.Equal(AnimalLayout.QueryCancel, dyn[L.FoodQueryStatus]);
        Assert.Equal(AnimalLayout.QueryCancel, dyn[L.PathQueryStatus]);
        Assert.Equal(77u, _g.U32(10, AnimalComponents.Dynamic, L.FoodQueryId));
        Assert.Equal(78u, _g.U32(10, AnimalComponents.Dynamic, L.PathQueryId));
        Assert.Equal(AnimalSearch.Ending, Animals.Find(cat)!.FeederSearch);
        Assert.Equal(910u, _g.U32(10, AnimalComponents.Common, L.CommonQueryId));  // kept until the game can take it

        var r = Run(t);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal([77u, 78u, 910u], _g.Cancelled);  // each query by the game's own cancel, the bed search's after the slot was free
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.CommonQueryId));
        Assert.Equal(AnimalLayout.QueryWait, dyn[L.FoodQueryStatus]);  // and a new feeder search
    }

    [Fact]
    public void Reset_never_drops_the_bed_search_query_before_the_game_took_it_to_cancel()
    {
        var cat = _g.Animal(10, bed: 201);
        _g.Target(201, bed: true, occupant: 10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.FoodQueryId, 77);

        var r = Run(Animals.Reset(cat), () =>
        {
            if (_g.U32(10, AnimalComponents.Common, L.CommonQueryId) != 0) return;
            Assert.True(_g.Cancelled.Contains(910) ||
                        (_g.U32(10, AnimalComponents.Dynamic, L.FoodQueryId) == 910 && dyn[L.FoodQueryStatus] == AnimalLayout.QueryCancel),
                        "the search forgot its query before the game had it to cancel");
        });
        Assert.True(r.Ok, r.Reason);
        Assert.Contains(910u, _g.Cancelled);
    }

    [Fact]
    public void A_query_the_game_ended_itself_meanwhile_is_not_cancelled_again()
    {
        var cat = _g.Animal(10);
        var t = Animals.Reset(cat);
        FakeAnimalGame.Put(_g.Components[(10, AnimalComponents.Common)], L.CommonQueryId, 0);  // the game's bed search took results
        var r = Run(t);
        Assert.True(r.Ok, r.Reason);
        Assert.Empty(_g.Cancelled);
        Assert.Equal(AnimalLayout.QueryWait, _g.Components[(10, AnimalComponents.Dynamic)][L.FoodQueryStatus]);
    }

    [Fact]
    public void A_cancel_the_games_search_trigger_overwrote_is_made_again()
    {
        var cat = _g.Animal(10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.FoodQueryId, 77);  // stuck: it never answers
        var t = Animals.Reset(cat);
        _g.Step();
        Assert.Equal(AnimalLayout.QueryCancel, dyn[L.FoodQueryStatus]);
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;  // the game's periodic trigger, in the step it would have cancelled
        AnimalRuntime.Pump();
        var r = Run(t);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal([77u, 910u], _g.Cancelled);
    }

    [Fact]
    public void Closing_a_hosted_world_ends_its_resets_and_forgets_its_waiting_queries()
    {
        long now = 1_000_000;
        AnimalRuntime.NowMs = () => now;
        using var repair = Animals.AutoRepair();
        var cat = _g.Animal(10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.FoodQueryId, 77);
        AnimalRuntime.Look(_g, L);
        var pending = Animals.Reset(_g.Animal(11));
        _g.Step();
        Assert.False(pending.IsCompleted);

        Events.Post(new ServerStoppingEvent(1, "world-stopping"));

        Assert.True(pending.IsCompletedSuccessfully);
        Assert.False(pending.Result.Ok);
        Assert.Equal(0, AnimalRuntime.Running);
        now += 65_000;
        // The next world can reuse both the animal id and the query id. Its first sighting starts a fresh timer.
        AnimalRuntime.Look(_g, L);
        Assert.False(AnimalRuntime.Resetting(cat));
        now += 65_000;
        AnimalRuntime.Look(_g, L);
        Assert.True(AnimalRuntime.Resetting(cat));  // the mod's opt-in stays active
    }

    [Fact]
    public void A_reset_the_game_never_takes_answers_not_ok_after_30_s()
    {
        long now = 1_000_000;
        AnimalRuntime.NowMs = () => now;
        _g.FoodProgram = false;  // the food program never runs for it
        var cat = _g.Animal(10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.FoodQueryId, 77);
        var t = Animals.Reset(cat);
        for (var i = 0; i < 50; i++) Tick();  // 50 steps in no time: still waiting for the game
        Assert.False(t.IsCompleted);
        now += AnimalRuntime.ResetMs + 1;
        var r = Run(t);
        Assert.False(r.Ok);
        Assert.Contains("did not end", r.Reason);
        Assert.Equal(910u, _g.U32(10, AnimalComponents.Common, L.CommonQueryId));  // nothing dropped behind the game's back
        Assert.Equal(0, AnimalRuntime.Running);
    }

    [Fact]
    public void Reset_keeping_the_bed_keeps_both_ends_of_it()
    {
        var cat = _g.Animal(10, bed: 201, target: 201);
        _g.Target(201, bed: true, occupant: 10);
        _g.Target(101, bed: false, occupant: 10);

        var r = Run(Animals.Reset(cat, keepBed: true));

        Assert.True(r.Ok, r.Reason);
        Assert.Equal(201u, _g.U32(10, AnimalComponents.Common, L.BedId));
        Assert.Equal(201u, _g.U32(10, AnimalComponents.Common, L.TargetId));
        Assert.Equal(10u, _g.U32(201, AnimalComponents.Target, L.Occupant));
        Assert.Equal(0u, _g.U32(101, AnimalComponents.Target, L.Occupant));
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.CommonQueryId));
        Assert.Equal([910u], _g.Cancelled);
    }

    [Fact]
    public void Reset_writes_on_the_live_bytes_a_feeder_the_game_gave_to_another_animal_meanwhile_stays_his()
    {
        var cat = _g.Animal(10);
        _g.Target(101, bed: false, occupant: 10);
        var t = Animals.Reset(cat);
        FakeAnimalGame.Put(_g.Components[(101, AnimalComponents.Target)], L.Occupant, 11);  // the game, before the write runs
        Assert.True(Run(t).Ok);
        Assert.Equal(11u, _g.U32(101, AnimalComponents.Target, L.Occupant));
    }

    [Fact]
    public void A_write_the_game_could_not_take_makes_the_answer_not_ok()
    {
        var cat = _g.Animal(10);
        var t = Animals.Reset(cat);
        _g.Components.Remove((10, AnimalComponents.Common));  // the animal went away before the step
        var r = Run(t);
        Assert.False(r.Ok);
        Assert.Contains("NpcCommon", r.Reason);
        Assert.Equal(0, AnimalRuntime.Running);
    }

    [Fact]
    public void Reset_of_something_that_is_not_a_tamed_animal_is_refused_at_the_call()
    {
        _g.Animal(13, tame: false);
        Assert.Throws<ArgumentException>(() => { _ = Animals.Reset(new EntityId(13)); });
        Assert.Throws<ArgumentException>(() => { _ = Animals.Reset(new EntityId(99)); });
        Assert.Empty(_g.Edits);
    }

    // ---- events and AutoRepair ----

    [Fact]
    public void The_watch_posts_hunger_and_lost_beds_and_says_nothing_of_an_animal_seen_first()
    {
        var hungry = new List<AnimalHungryChangedEvent>();
        var lost = new List<AnimalBedLostEvent>();
        using var s1 = Events.On<AnimalHungryChangedEvent>(hungry.Add);
        using var s2 = Events.On<AnimalBedLostEvent>(lost.Add);
        var cat = _g.Animal(10, bed: 201, needs: 0);
        var goat = _g.Animal(12, kind: 5, needs: 1 << 2);  // hungry from the start: nothing to say about it
        AnimalRuntime.Look(_g, L);
        Assert.Empty(hungry);
        Assert.Empty(lost);

        _g.Components[(10, AnimalComponents.Saved)][L.Needs] = (1 << 2) | 1;
        FakeAnimalGame.Put(_g.Components[(10, AnimalComponents.Common)], L.BedId, 0);
        _g.Components[(12, AnimalComponents.Saved)][L.Needs] = 0;
        AnimalRuntime.Look(_g, L);

        Assert.Equal(2, hungry.Count);
        Assert.Contains(hungry, e => e.Animal == cat && e.Hungry && e.Needs == (AnimalNeeds.Food | AnimalNeeds.Shelter));
        Assert.Contains(hungry, e => e.Animal == goat && !e.Hungry);
        var bed = Assert.Single(lost);
        Assert.Equal(cat, bed.Animal);
        Assert.Equal(new EntityId(201), bed.Bed);
        Assert.True(bed.Involves(new EntityId(201)) && hungry[0].Involves(hungry[0].Animal));

        AnimalRuntime.Look(_g, L);  // nothing changed since
        Assert.Equal(2, hungry.Count);
        Assert.Single(lost);
    }

    // A late call (code of a mod that already unloaded: its thread, a timer, an await) used to add a request that its unload,
    // already past, never took back (or, with no mod on its thread, one of Kiln's own): repairs on for good.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_asks_for_no_AutoRepair()
    {
        var old = new ModContext(new ModInfo("late-repair", "late-repair", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 0x7b01 };
        Kiln.TestKit.LateCalls.LateCall(old, () => Animals.AutoRepair(TimeSpan.FromSeconds(30)).Dispose(), () => Animals.AutoRepairAfter, refused: static _ => false);
        Kiln.TestKit.LateCalls.LateCall(old, () => _ = Animals.AutoRepair(TimeSpan.FromSeconds(30)), () => Animals.AutoRepairAfter, refused: static _ => false);
        Assert.Null(Animals.AutoRepairAfter);
    }

    // The retired instance's own call (Kiln running the mod's code as it unloads, the instance on the thread; review3 For R6
    // B10): 0.2.0-dev.33.23 made AutoRepair's checks (the tick thread and the animals rows: UseWrite, UseRead) and then asked
    // for repairs, which its unload, already past, never took back. 1.0 makes the same checks, each throwing as there, and
    // then asks for nothing, logged once (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void The_retired_instances_AutoRepair_gets_33_23s_checks_and_throws_and_then_asks_for_nothing()
    {
        var old = new ModContext(new ModInfo("retired-repair", "retired-repair", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 0x7b02 };
        old.Retire();
        var onTick = new LogBackend(tick: true);
        var offTick = new LogBackend(tick: false);
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = old;
        string Try(Func<string> call)
        {
            try { return call(); }
            catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
        }
        List<string> answers = [];
        try
        {
            Backend.Current = onTick;
            answers.Add(Try(() => { Animals.AutoRepair(TimeSpan.FromSeconds(30)).Dispose(); return $"repair {Animals.AutoRepairAfter?.ToString() ?? "off"}"; }));
            Backend.Current = offTick;
            answers.Add(Try(() => { Animals.AutoRepair(TimeSpan.FromSeconds(30)).Dispose(); return $"repair {Animals.AutoRepairAfter?.ToString() ?? "off"}"; }));
        }
        finally
        {
            ModContext.CurrentMod = outer;
            Backend.Current = new TickBackend();
        }
        Assert.Equal(["repair off", "InvalidOperationException: Animals.AutoRepair must be called on the tick thread (use Scheduler.Post)"], answers);
        Assert.Null(Animals.AutoRepairAfter);
        Assert.Single(onTick.Lines, l => l.Contains("retired-repair: Animals.AutoRepair was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
        Assert.Empty(offTick.Lines);
    }

    private sealed class LogBackend(bool tick) : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => "test";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { lock (Lines) Lines.Add(text); }
    }

    [Fact]
    public void AutoRepair_is_off_until_asked_and_resets_an_animal_whose_feeder_search_waits_on_one_query()
    {
        long now = 1_000_000;
        AnimalRuntime.NowMs = () => now;
        var cat = _g.Animal(10, bed: 201);
        _g.Target(201, bed: true, occupant: 10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        FakeAnimalGame.Put(dyn, L.FoodQueryId, 77);
        _g.Animal(11);  // a healthy one: no search waits

        Assert.Null(Animals.AutoRepairAfter);
        AnimalRuntime.Look(_g, L);
        now += 120_000;
        AnimalRuntime.Look(_g, L);
        Assert.Equal(0, AnimalRuntime.Running);  // off: Kiln repairs nothing on its own

        Assert.Throws<ArgumentOutOfRangeException>(() => Animals.AutoRepair(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Animals.AutoRepair(TimeSpan.FromSeconds(-1)));
        // Thresholds below 5 s are accepted with a warning (W31).
        using (var quick = Animals.AutoRepair(TimeSpan.FromSeconds(1)))
            Assert.Equal(TimeSpan.FromSeconds(1), Animals.AutoRepairAfter);
        using var slow = Animals.AutoRepair(TimeSpan.FromSeconds(90));
        var on = Animals.AutoRepair(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), Animals.AutoRepairAfter);  // the shortest counts
        now += 10_000;
        AnimalRuntime.Look(_g, L);  // waiting 130 s on query 77 now
        Assert.True(AnimalRuntime.Resetting(cat));
        Assert.False(AnimalRuntime.Resetting(new EntityId(11)));
        for (var i = 0; i < 10 && AnimalRuntime.Running > 0; i++) Tick();
        Assert.Equal(0, AnimalRuntime.Running);
        Assert.Equal([77u, 910u], _g.Cancelled);
        Assert.Equal(201u, _g.U32(10, AnimalComponents.Common, L.BedId));  // AutoRepair keeps the bed

        on.Dispose();
        Assert.Equal(TimeSpan.FromSeconds(90), Animals.AutoRepairAfter);
        slow.Dispose();
        Assert.Null(Animals.AutoRepairAfter);
    }

    [Fact]
    public void AutoRepair_leaves_a_search_that_moves_on_to_new_queries_alone()
    {
        long now = 1_000_000;
        AnimalRuntime.NowMs = () => now;
        _g.Animal(10);
        var dyn = _g.Components[(10, AnimalComponents.Dynamic)];
        dyn[L.FoodQueryStatus] = AnimalLayout.QueryWait;
        using var on = Animals.AutoRepair(TimeSpan.FromSeconds(10));
        for (uint q = 1; q < 20; q++)
        {
            FakeAnimalGame.Put(dyn, L.FoodQueryId, q);  // a new search (a new query) every 8 s
            AnimalRuntime.Look(_g, L);
            now += 8_000;
        }
        Assert.Equal(0, AnimalRuntime.Running);
    }

    // ---- Fits and BedsFor ----

    [Fact]
    public void Fits_by_kind_and_by_entities_make_the_games_test()
    {
        var cat = _g.Animal(10);
        var farm = _g.Target(205, bed: true, kinds: 1 << 2);
        var pet = _g.Target(206, bed: true, kinds: 1 << 10);
        var any = _g.Target(207, bed: true);
        Assert.False(Animals.Target(farm)!.Fits(AnimalKind.Cat));
        Assert.True(Animals.Target(farm)!.Fits(AnimalKind.Goat));
        Assert.True(Animals.Target(pet)!.Fits(AnimalKind.Dog));
        Assert.False(Animals.Target(pet)!.Fits(AnimalKind.Unknown));
        Assert.True(Animals.Target(any)!.Fits(AnimalKind.Unknown));
        Assert.False(Animals.Fits(cat, farm));
        Assert.True(Animals.Fits(cat, pet));
        Assert.False(Animals.Fits(cat, new EntityId(999)));
        Assert.False(Animals.Fits(pet, cat));
    }

    [Fact]
    public void BedsFor_lists_the_beds_the_games_search_would_pick_from_nearest_first()
    {
        var cat = _g.Animal(10, bed: 210, home: (100, 10, 10));  // bed radius 50 m around its home
        _g.Positions[10] = new WorldPosition(140, 10, 10);
        _g.Target(110, bed: true, kinds: 1 << 10);                 // at x 110: free, a pet bed
        _g.Target(130, bed: true);                                 // at x 130: free, every kind; nearer the cat
        _g.Target(210, bed: true, occupant: 10);                   // at x 210: its own, but 110 m from home
        _g.Target(120, bed: true, occupant: 11);                   // another's
        _g.Target(125, bed: true, kinds: 1 << 2);                  // a farm bed
        _g.Target(135, bed: true, available: false);               // in water
        _g.Target(140, bed: false);                                // a feeder
        Assert.Equal([new EntityId(130), new EntityId(110)], Animals.BedsFor(cat).Select(b => b.Entity));
        Assert.Empty(Animals.BedsFor(new EntityId(110)));
        var homeless = _g.Animal(20);  // no home, no place: every bed that fits and is free, by entity
        Assert.Equal([new EntityId(110), new EntityId(130)], Animals.BedsFor(homeless).Select(b => b.Entity));
    }

    // ---- beds ----

    [Fact]
    public void AssignBed_links_both_ends_frees_the_old_bed_and_displaces_the_sleeper()
    {
        var cat = _g.Animal(10, bed: 201, target: 201);
        var dog = _g.Animal(11, kind: 12, bed: 203, target: 203);
        _g.Target(201, bed: true, occupant: 10);
        var bed = _g.Target(203, bed: true, occupant: 11);

        var r = Done(Animals.AssignBed(cat, bed));

        Assert.True(r.Ok, r.Reason);
        Assert.Equal(bed, r.Bed);
        Assert.Equal(dog, r.Displaced);
        Assert.Equal(203u, _g.U32(10, AnimalComponents.Common, L.BedId));
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.TargetId));  // it no longer walks to its old bed
        Assert.Equal(10u, _g.U32(203, AnimalComponents.Target, L.Occupant));
        Assert.Equal(0u, _g.U32(201, AnimalComponents.Target, L.Occupant));
        Assert.Equal(0u, _g.U32(11, AnimalComponents.Common, L.BedId));
        Assert.Equal(0u, _g.U32(11, AnimalComponents.Common, L.TargetId));
        Assert.Equal(910u, _g.U32(10, AnimalComponents.Common, L.CommonQueryId));  // AssignBed leaves the searches alone
    }

    [Fact]
    public void AssignBed_asks_no_kind_or_distance_a_cat_may_have_a_farm_pillow()
    {
        var cat = _g.Animal(10);
        var pillow = _g.Target(205, bed: true, kinds: 1 << 2);
        Assert.False(Animals.Target(pillow)!.Fits(Animals.Find(cat)!));
        var r = Done(Animals.AssignBed(cat, pillow));
        Assert.True(r.Ok, r.Reason);
        Assert.True(r.Displaced.IsNone);
        Assert.Equal(205u, _g.U32(10, AnimalComponents.Common, L.BedId));
    }

    [Fact]
    public void AssignBed_refuses_a_feeder_or_no_bed_at_the_call()
    {
        var cat = _g.Animal(10);
        var bowl = _g.Target(101, bed: false);
        Assert.Throws<ArgumentException>(() => { _ = Animals.AssignBed(cat, bowl); });
        Assert.Throws<ArgumentException>(() => { _ = Animals.AssignBed(cat, EntityId.None); });
        Assert.Throws<ArgumentException>(() => { _ = Animals.AssignBed(cat, new EntityId(500)); });
        Assert.Empty(_g.Edits);
    }

    [Fact]
    public void UnassignBed_takes_both_ends()
    {
        var cat = _g.Animal(10, bed: 201, target: 201);
        _g.Target(201, bed: true, occupant: 10);
        var r = Done(Animals.UnassignBed(cat));
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.BedId));
        Assert.Equal(0u, _g.U32(10, AnimalComponents.Common, L.TargetId));
        Assert.Equal(0u, _g.U32(201, AnimalComponents.Target, L.Occupant));
        Assert.False(Animals.Find(cat)!.HasBed);
    }

    // ---- home ----

    [Fact]
    public void SetHome_writes_the_saved_home()
    {
        var cat = _g.Animal(10, home: (1, 2, 3));
        Assert.True(Done(Animals.SetHome(cat, new WorldPosition(3800.5, 835, 1624.25))).Ok);
        Assert.Equal(new WorldPosition(3800.5, 835, 1624.25), Animals.Find(cat)!.Home);
    }

    [Theory]
    [InlineData(double.NaN, 100, 100)]
    [InlineData(0, 0, 0)]
    [InlineData(-600, 100, 100)]
    [InlineData(100, 3_100, 100)]
    public void SetHome_refuses_a_place_that_is_no_home(double x, double y, double z)
    {
        var cat = _g.Animal(10);
        Assert.Throws<ArgumentException>(() => { _ = Animals.SetHome(cat, new WorldPosition(x, y, z)); });
        Assert.Empty(_g.Edits);
    }

    // ---- capabilities ----

    [Fact]
    public void Without_the_layout_every_call_says_animals_read_is_off()
    {
        _g.LayoutValue = null;
        _g.LayoutWhy = "kiln.types is not running";
        var e = Assert.Throws<KilnUnavailableException>(() => Animals.List());
        Assert.Equal(Animals.ReadCapability, e.Capability);
        Assert.Throws<KilnUnavailableException>(() => { _ = Animals.Reset(new EntityId(10)); });
        Assert.False(Animals.CanRead);
        Assert.False(Animals.CanWrite);
    }

    [Fact]
    public void Without_declared_writes_the_reads_work_and_the_writes_say_animals_write_is_off()
    {
        _g.Writable = false;
        var cat = _g.Animal(10);
        Assert.Single(Animals.List());
        var e = Assert.Throws<KilnUnavailableException>(() => { _ = Animals.Reset(cat); });
        Assert.Equal(Animals.WriteCapability, e.Capability);
        Assert.True(Animals.CanRead);
        Assert.False(Animals.CanWrite);
        Assert.Empty(_g.Edits);
    }
}

[CollectionDefinition("Animals", DisableParallelization = true)]
public sealed class AnimalsCollection;

// Reset writes keen::animal::AnimalQueryStatus numbers; AnimalLayout.Resolve gives no layout on a build whose numbers
// differ (game-values gate: an enum number comes from the running build)
public sealed class AnimalQueryStatusTests
{
    private static readonly (string, long)[] Shipped = [("Idle", 0), ("Requested", 1), ("WaitForResult", 2), ("Canceled", 3)];

    [Fact]
    public void The_shipped_builds_query_status_numbers_match() => Assert.True(AnimalLayout.QueryStatusMatches(Shipped));

    [Fact]
    public void A_build_with_other_query_status_numbers_gets_no_layout()
    {
        Assert.False(AnimalLayout.QueryStatusMatches([("Idle", 0), ("Requested", 1), ("Queued", 2), ("WaitForResult", 3), ("Canceled", 4)]));
        Assert.False(AnimalLayout.QueryStatusMatches([("Idle", 0), ("Requested", 1), ("WaitForResult", 2)]));  // no Canceled
        Assert.False(AnimalLayout.QueryStatusMatches([]));
    }
}
