// SPDX-License-Identifier: MIT
// NativeTaming offline, over a made-up world holding the game's taming components as bytes (docs/re/taming.md): the
// reads of Wildlife / DynamicWildlife, the phases, the step's refusals (not eating, complete, tamed, another pet sequence),
// the bait placement in front of the animal, and the watch's events (a step, a startle, a bait eaten without a step, the
// tame). What the game does is the lab probe mods/tests/native-taming-test.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]   // Backend.Current and the runtimes' seams are process-wide: never two such test classes at once
public sealed class NativeTamingTests : IDisposable
{
    private static readonly Guid DogBait = Guid.Parse("21eb90be-0ff2-477d-a804-dee22e9a2623");
    private static readonly EntityId Dog = new(2042);

    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    internal sealed class FakeWorld : INativeTamingWorld
    {
        public readonly Dictionary<(EntityId, string), byte[]> Parts = new();
        public readonly Dictionary<EntityId, Dictionary<string, string>> Fields = new();
        public readonly Dictionary<EntityId, Guid> Templates = new();
        public int FieldReads;
        public readonly HashSet<EntityId> Alive = new();
        public readonly List<(Guid Template, WorldPosition At)> Spawned = new();
        public readonly List<(EntityId, Guid)> Played = new();
        public WorldPosition At = new(10, 5, 20);
        public float? YawDeg = 0;
        public bool PlayOk = true;

        public byte[]? ReadBytes(EntityId e, string component) => Parts.TryGetValue((e, component), out var b) ? (byte[])b.Clone() : null;

        public string? TemplateField(EntityId e, string path)
        {
            FieldReads++;
            return Fields.TryGetValue(e, out var f) && f.TryGetValue(path, out var v) ? v : null;
        }

        public Guid? TemplateOf(EntityId e) => Templates.TryGetValue(e, out var g) ? g : null;
        public bool Has(EntityId e, string component) => Parts.ContainsKey((e, component));
        public bool Exists(EntityId e) => Alive.Contains(e);
        // kiln.world's scan; Finds counts the calls, FindThrows answers as kiln.world does off the server world's thread
        public int Finds;
        public Exception? FindThrows;
        public IReadOnlyList<EntityId> Find(string component)
        {
            Finds++;
            if (FindThrows is { } x) throw x;
            return Parts.Keys.Where(k => k.Item2 == component).Select(k => k.Item1).ToList();
        }
        public WorldPosition? Position(EntityId e) => Alive.Contains(e) ? At : null;
        public float? Yaw(EntityId e) => YawDeg;

        // NativeTaming.PlaceBait's seams: the ground below a point, the spawn with the engine's refusal, spawn publication and stamped cleanup
        public double? GroundY = 4.6;
        public string GroundWhy = "Unloaded: no voxel data there";
        public readonly List<(WorldPosition From, double MaxDown)> GroundAsked = new();
        public string? SpawnWhy;
        public bool Ready = true;
        public bool NoSerial;
        public ulong NativeSession = 1;
        public readonly Dictionary<EntityId, uint> Generations = new();
        public readonly List<EntityRef> Published = new();
        public Action<EntityRef>? OnPublish;
        public bool RejectDestroy;
        public bool FailLookup;
        public bool BaitReady(Guid template, out string? why)
        {
            why = Ready ? null : "no FoodBait";
            return Ready;
        }

        // the mod each ray, spawn and spawn notice of a bait ran for (its ray budget, EntitySpawnedEvent.Origin)
        public readonly List<(string Call, string? Mod)> RanFor = new();
        private void Ran(string call) => RanFor.Add((call, ModContext.CurrentMod?.Info.Id));

        public BaitIdentity Identity(EntityId entity)
        {
            if (FailLookup) throw new InvalidOperationException("identity offline");
            return Alive.Contains(entity) ? new(entity, NativeSession, Generations.GetValueOrDefault(entity, 1u)) : default;
        }

        public void PublishBait(EntityRef bait, Guid template, WorldPosition at)
        {
            Ran("publish");
            Published.Add(bait);
            OnPublish?.Invoke(bait);
        }

        public WorldPosition? GroundBelow(WorldPosition from, double maxDown, out string? why)
        {
            Ran("ray");
            GroundAsked.Add((from, maxDown));
            why = GroundY is null ? GroundWhy : null;
            return GroundY is { } y ? new WorldPosition(from.X, y, from.Z) : null;
        }

        // a spawn serial per bait, as the entity source stamps one: an id taken again by another entity has another
        public readonly Dictionary<EntityId, ulong> Serials = new();

        public EntityRef SpawnBait(Guid template, WorldPosition at, out string? why)
        {
            why = SpawnWhy;
            if (SpawnWhy is not null) return EntityRef.None;
            Ran("spawn");
            Spawned.Add((template, at));
            var e = new EntityId(9000u + (uint)Spawned.Count);
            Alive.Add(e);
            Templates[e] = template;
            Parts[(e, "DoNotSave")] = [1];
            Serials[e] = NoSerial ? 0 : 100u + (ulong)Spawned.Count;
            return new EntityRef(e, Serials[e]);
        }

        public bool BaitAlive(EntityRef bait) => Alive.Contains(bait.Id) && Serials.TryGetValue(bait.Id, out var s) && s == bait.Serial;
        public bool DestroyBait(EntityRef bait) => !RejectDestroy && BaitAlive(bait) && Destroy(bait.Id);

        public bool PlaySequence(EntityId e, Guid sequence)
        {
            Played.Add((e, sequence));
            return PlayOk;
        }

        public double Now { get; set; } = 50;
        public readonly List<(EntityId Entity, PlayerRef Player)> InGame = new();
        public IReadOnlyList<(EntityId Entity, PlayerRef Player)> PlayersInGame() => InGame;
        public readonly Dictionary<EntityId, string> Ids = new();
        public string? CreatureIdOf(EntityId e) => Ids.TryGetValue(e, out var id) ? id : null;
        public readonly List<EntityId> Destroyed = new();
        public Exception? DestroyThrows;
        public bool Destroy(EntityId e)
        {
            if (DestroyThrows is { } x) throw x;
            Destroyed.Add(e);
            return Alive.Remove(e);
        }

        // as the game has it (lab 11-27): the taming setup in the Wildlife template, read by its reflection paths; the
        // entity has DynamicWildlife and no Wildlife component
        public void AddDog(EntityId e, byte steps = 2, bool tameable = true, Guid? petSequence = null, Guid? template = null)
        {
            Fields[e] = new Dictionary<string, string>
            {
                ["Wildlife.enabledFeatures"] = tameable ? "Roaming|Flee|Tameable|RunAway" : "Roaming|Flee|RunAway",
                ["Wildlife.tamingSetup.favoriteFood"] = DogBait.ToString(),
                ["Wildlife.tamingSetup.necessaryTamingSteps"] = steps.ToString(),
                ["Wildlife.tamingSetup.foodBaitSensorRange"] = "8.5",
                ["Wildlife.tamingSetup.foodBaitEatMaxDuration"] = "16",
                ["Wildlife.tamingPetInteractionSequence"] = (petSequence ?? NativeTamingRuntime.PlayerPetSequence).ToString(),
            };
            Templates[e] = template ?? Guid.NewGuid();
            Parts[(e, "DynamicWildlife")] = new byte[NativeTamingRuntime.DynamicSize];
            Alive.Add(e);
        }

        // ate: the game's mark of a finished meal (hasFullyAtenFoodBait): set when it ate a bait to the end or a step took it,
        // and kept until its next meal starts; clear while it eats and after a bait went away mid-meal
        public void Set(EntityId e, byte state, uint bait = 0, byte progress = 0, bool ate = false)
        {
            var d = Parts[(e, "DynamicWildlife")];
            d[NativeTamingRuntime.State] = state;
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(NativeTamingRuntime.Bait), bait);
            d[NativeTamingRuntime.Progress] = progress;
            d[AteAt] = ate ? (byte)1 : (byte)0;
        }
    }

    // DynamicWildlife.hasFullyAtenFoodBait on the server builds of sigdb (taming/DynamicWildlife.hasFullyAtenFoodBait)
    internal const int AteAt = 0x8d;

    internal static void InstallLayouts()
    {
        NativeTamingRuntime.DynamicLayout = () => new(0xb0, [0, 0x88, 0x8e]);
        NativeTamingRuntime.MealLayout = () => new(0xb0, [AteAt]);
        NativeTamingRuntime.ActorLayout = () => new(3832, [0x78, 0x80]);
        NativeTamingRuntime.OfferLayout = () => new(0x38, [0, 0x18]);
    }

    private readonly FakeWorld _w = new();
    private readonly List<KilnEvent> _events = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;

    public NativeTamingTests()
    {
        Kiln.Backend.Current = new Backend();
        NativeTamingRuntime.Reset();
        InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Available = () => true;
        NativeTamingRuntime.Sink = _events.Add;
        NativeTamingRuntime.Listening = () => true;
        _w.AddDog(Dog);
    }

    public void Dispose()
    {
        NativeTamingRuntime.Reset();
        Kiln.Backend.Current = _was;
    }

    [Fact]
    public void A_wild_dog_reads_as_the_game_has_it()
    {
        var s = NativeTaming.Read(Dog)!;
        Assert.Equal((true, 0, 2, NativeTamingPhase.Wild, DogBait, 8.5, 16.0), (s.Tameable, s.Progress, s.Required, s.Phase, s.BaitTemplate, s.SensorRangeMeters, s.EatSeconds));
        Assert.Null(s.TamedBy);
        _w.Set(Dog, 14, bait: 9001);
        Assert.Equal((NativeTamingPhase.PursuingBait, new EntityId(9001)), (NativeTaming.Read(Dog)!.Phase, NativeTaming.Read(Dog)!.Bait));
        _w.Set(Dog, 15, bait: 9001, progress: 1);
        Assert.Equal((NativeTamingPhase.EatingBait, 1), (NativeTaming.Read(Dog)!.Phase, NativeTaming.Read(Dog)!.Progress));
        _w.Parts[(Dog, "IsTame")] = new byte[1];
        Assert.Equal(NativeTamingPhase.Tamed, NativeTaming.Read(Dog)!.Phase);
        Assert.Null(NativeTaming.Read(new EntityId(5)));
        _w.AddDog(new EntityId(7), tameable: false);
        Assert.False(NativeTaming.Read(new EntityId(7))!.Tameable);
        _w.AddDog(new EntityId(8));
        _w.Parts[(new EntityId(8), "DynamicWildlife")] = new byte[16];  // another build's layout: refused, not misread
        Assert.Null(NativeTaming.Read(new EntityId(8)));
        _w.Parts[(new EntityId(9), "DynamicWildlife")] = new byte[NativeTamingRuntime.DynamicSize];   // no Wildlife template
        Assert.Null(NativeTaming.Read(new EntityId(9)));
    }

    [Fact]
    public void The_taming_setup_is_read_once_per_template()
    {
        Assert.NotNull(NativeTaming.Read(Dog));
        var reads = _w.FieldReads;
        Assert.True(reads > 0);
        NativeTaming.Read(Dog);
        _w.AddDog(new EntityId(30), template: _w.Templates[Dog]);   // another dog of the same template
        Assert.Equal(2, NativeTaming.Read(new EntityId(30))!.Required);
        Assert.Equal(reads + 2, _w.FieldReads);   // only the steps again, once a read (the registry's tamingSteps is live)
    }

    [Fact]
    public void A_step_is_refused_unless_the_animal_eats_its_bait_and_needs_it()
    {
        Assert.Equal("NotEating", Reason(NativeTaming.PetStep(Dog)));
        _w.Set(Dog, 15, bait: 9001, progress: 2);
        Assert.Equal("Complete", Reason(NativeTaming.PetStep(Dog)));
        _w.Set(Dog, 15, bait: 9001, progress: 1);
        var ok = NativeTaming.PetStep(Dog);
        Assert.True(ok.Ok);
        Assert.Equal((Dog, NativeTamingRuntime.AnimalPetSequence), Assert.Single(_w.Played));
        _w.PlayOk = false;
        Assert.Equal("SequenceRefused", Reason(NativeTaming.PetStep(Dog)));
        _w.AddDog(new EntityId(11), petSequence: Guid.NewGuid());
        _w.Set(new EntityId(11), 15, bait: 9002);
        Assert.Equal("OtherPetSequence", Reason(NativeTaming.PetStep(new EntityId(11))));
        _w.AddDog(new EntityId(12), tameable: false);
        Assert.Equal("NotTameable", Reason(NativeTaming.PetStep(new EntityId(12))));
        Assert.Equal("NotWild", Reason(NativeTaming.PetStep(new EntityId(13))));
        _w.Parts[(Dog, "IsTame")] = new byte[1];
        Assert.Equal("Tamed", Reason(NativeTaming.PetStep(Dog)));
        Assert.Equal(2, _w.Played.Count);  // the step and the refused play; nothing else played
        NativeTamingRuntime.Available = () => false;
        Assert.Equal(NativeTaming.Capability, Assert.Throws<KilnUnavailableException>(() => NativeTaming.PetStep(Dog)).Capability);
    }

    private static string Reason(NativeStepResult r) => r.Ok ? "ok" : r.Reason!.Split(':')[0];

    [Fact]
    public async Task Its_own_bait_is_placed_in_front_of_it_and_nothing_else_is()
    {
        NativeTamingRuntime.BaitOn = () => true;
        NativeBaitRuntime.Owner = () => "mod";
        NativeBaitRuntime.Phase = () => ServerPhase.Running;
        _w.YawDeg = 90;  // facing +X
        var task = NativeTaming.PlaceBait(Dog);
        var (template, at) = Assert.Single(_w.Spawned);
        Assert.Equal(DogBait, template);
        Assert.Equal(12.5, at.X, 3);
        Assert.Equal(4.65, at.Y, 3);
        Assert.Equal(20, at.Z, 3);
        Assert.False(task.IsCompleted);
        _w.Set(Dog, 14, bait: 9001);
        NativeTamingRuntime.Tick(5);
        Assert.Equal(new EntityId(9001), await task);
        _w.Set(Dog, 0, bait: 0);
        var explicitTask = NativeTaming.PlaceBait(Dog, new WorldPosition(11, 5, 20));
        Assert.Equal(new WorldPosition(11, 5, 20), _w.Spawned[1].At);
        _w.Set(Dog, 14, bait: 9002);
        NativeTamingRuntime.Tick(10);
        Assert.Equal(new EntityId(9002), await explicitTask);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = NativeTaming.PlaceBait(Dog, distance: -1); });
        _w.AddDog(new EntityId(7), tameable: false);
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(new EntityId(7)); });
    }

    [Fact]
    public void The_watch_reports_steps_startles_wasted_baits_and_the_tame()
    {
        NativeTamingRuntime.Tick(5);    // first look: the baseline, no event
        Assert.Empty(_events);
        _w.Alive.Add(new EntityId(9001));
        _w.Set(Dog, 15, bait: 9001);
        NativeTamingRuntime.Tick(10);
        Assert.Empty(_events);
        // eaten to the end without a petting: the bait is gone, no step, and the game marked the meal done
        _w.Alive.Remove(new EntityId(9001));
        _w.Set(Dog, 0, ate: true);
        NativeTamingRuntime.Tick(15);
        var wasted = Assert.IsType<NativeBaitEatenEvent>(Assert.Single(_events));
        Assert.Equal((Dog, new EntityId(9001), false), (wasted.Creature, wasted.Bait, wasted.Counted));
        // a step: the bait consumed with progress + 1
        _events.Clear();
        _w.Alive.Add(new EntityId(9002));
        _w.Set(Dog, 15, bait: 9002);
        NativeTamingRuntime.Tick(20);
        _w.Alive.Remove(new EntityId(9002));
        _w.Set(Dog, 0, progress: 1, ate: true);
        NativeTamingRuntime.Tick(25);
        var p = _events.OfType<NativeTamingProgressEvent>().Single();
        Assert.Equal((0, 1, 2, NativeTamingCause.Step), (p.Before, p.After, p.Required, p.Cause));
        Assert.True(_events.OfType<NativeBaitEatenEvent>().Single().Counted);
        // a startle costs it
        _events.Clear();
        _w.Set(Dog, 9, progress: 0);
        NativeTamingRuntime.Tick(30);
        Assert.Equal(NativeTamingCause.Startle, _events.OfType<NativeTamingProgressEvent>().Single().Cause);
        // two steps and the farm transformation
        _events.Clear();
        _w.Set(Dog, 0, progress: 2);
        _w.Parts[(Dog, "IsTame")] = new byte[1];
        NativeTamingRuntime.Tick(35);
        Assert.Equal(2, _events.OfType<NativeTamingProgressEvent>().Single().After);
        Assert.Equal(Dog, _events.OfType<NativeTamedEvent>().Single().Creature);
        // nothing changes, nothing is posted; the off-steps do no work
        _events.Clear();
        NativeTamingRuntime.Tick(40);
        NativeTamingRuntime.Tick(41);
        Assert.Empty(_events);
    }

    [Fact]
    public void Nobody_listening_reads_nothing()
    {
        NativeTamingRuntime.Listening = () => false;
        _w.Parts.Clear();
        NativeTamingRuntime.Tick(5);  // a Find would see no parts; nothing throws, nothing is posted
        Assert.Empty(_events);
    }

    // ---- review of dev.32 TAME ----------------------------------------------------------------------------------------

    // No server world runs in this test: a placement refuses before it spawns anything (docs/re/taming.md 11).
    [Fact]
    public void Without_a_server_world_a_bait_placement_refuses_loudly_and_spawns_nothing()
    {
        var e = Assert.Throws<KilnUnavailableException>(() => { _ = NativeTaming.PlaceBait(Dog); });
        Assert.Equal("taming.native_bait", e.Capability);
        Assert.Empty(_w.Spawned);
    }

    // The comment and the docs say a DynamicWildlife of another build's size is refused, but only a shorter one was: a
    // longer one (a game update that adds a field) was read at this build's offsets.
    [Fact]
    public void A_longer_DynamicWildlife_of_another_build_is_refused_too()
    {
        _w.Parts[(Dog, "DynamicWildlife")] = new byte[NativeTamingRuntime.DynamicSize + 16];
        Assert.Null(NativeTaming.Read(Dog));
        Assert.Equal("NotWild", Reason(NativeTaming.PetStep(Dog)));
        Assert.Empty(_w.Played);
    }

    // The creatures registry's tamingSteps is live (every animal of the entry, at once), but NativeTaming kept a template's
    // whole taming setup from its first read for the life of the process: after a registry edit Read, PetStep and the
    // watch went on with the old number of steps.
    [Fact]
    public void A_registry_edit_of_the_steps_shows_at_once()
    {
        Assert.Equal(2, NativeTaming.Read(Dog)!.Required);
        _w.Fields[Dog]["Wildlife.tamingSetup.necessaryTamingSteps"] = "3";   // creatures.tamingSteps = 3 on the dog's template
        Assert.Equal(3, NativeTaming.Read(Dog)!.Required);
        _w.Set(Dog, 15, bait: 9001, progress: 2);
        Assert.Equal("ok", Reason(NativeTaming.PetStep(Dog)));               // 2 of 3: it still needs a step
    }
}
