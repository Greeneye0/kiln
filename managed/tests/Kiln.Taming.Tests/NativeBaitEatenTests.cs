// SPDX-License-Identifier: MIT
// NativeBaitEatenEvent comes only for a meal the game itself finished. The game marks one in the animal's DynamicWildlife
// (hasFullyAtenFoodBait: set when it ate the bait to the end or a step took the bait, cleared when a meal starts, left clear
// when the bait goes away first; docs/re/taming.md 3 and 9.2). The watch used to take any bait gone mid-meal for eaten: in
// trial 5 a bait a mod destroyed 0.18 s into a 16 s meal was "eaten (no step)" (REVIEW-13 F3). Over NativeTamingTests'
// made-up world; the dog's states and marks after a meal are trial 5's scans (dev33/out/v1-bait/r13/fixtures).
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]   // Backend.Current and the runtimes' seams are process-wide: never two such test classes at once
public sealed class NativeBaitEatenTests : IDisposable
{
    private static readonly EntityId Dog = new(2042), Bot = new(16);
    private static readonly EntityId Thrown = new(9001), Next = new(9002);
    private static readonly PlayerRef BotRef = new(76561198000000016, Guid.Parse("00000000-0000-0000-0000-000000000016"), new EntityRef(Bot, 1));
    private const byte Roaming = 6, Alert = 4;

    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private readonly NativeTamingTests.FakeWorld _w = new();
    private readonly List<KilnEvent> _events = new();
    private readonly List<NativeBaitEatenEvent> _hooked = new();
    private readonly List<string> _logged = new();
    private readonly IDisposable _hook;
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private ulong _step;

    public NativeBaitEatenTests()
    {
        Kiln.Backend.Current = new Backend();
        NativeTamingRuntime.Reset();
        NativeTamingTests.InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Available = () => true;
        NativeTamingRuntime.Sink = _events.Add;
        NativeTamingRuntime.Listening = () => true;
        NativeTamingRuntime.Log = _logged.Add;
        _w.AddDog(Dog);
        _w.Ids[Dog] = "game:animal_wildlife_dog_05_white_ag2";
        _w.InGame.Add((Bot, BotRef));
        _hook = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook { BaitEaten = _hooked.Add });
        Tick();   // the watch's first look: the baseline
    }

    public void Dispose()
    {
        _hook.Dispose();
        NativeTamingRuntime.Reset();
        Kiln.Backend.Current = _was;
    }

    private void Tick()
    {
        _w.Now += 0.25;
        _step += 5;
        NativeTamingRuntime.Tick(_step);
    }

    // the animal starts a meal: the game's state 15 with the bait named, its mark cleared as a meal begins
    private void Eating(EntityId bait, EntityId? animal = null, byte progress = 0)
    {
        _w.Alive.Add(bait);
        _w.Set(animal ?? Dog, NativeTamingRuntime.StateEat, bait: bait.Value, progress: progress);
        Tick();
    }

    private List<NativeBaitEatenEvent> Eaten => _events.OfType<NativeBaitEatenEvent>().ToList();

    // Trial 5 'player': the dog ate the bait the bot threw to the end; the game destroyed it, marked the meal done and went
    // Roaming. 'placestep': a step took the next bait (update 15693: still state 15, no bait, progress 1, the mark set; 15706:
    // Roaming, the mark kept). One event for each meal, the hook once for each, none more while the mark stays set.
    [Fact]
    public void A_meal_the_game_finished_gives_one_BaitEaten()
    {
        Eating(Thrown);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming, ate: true);
        Tick();
        Tick();
        var ate = Assert.Single(Eaten);
        Assert.Equal((Dog, Thrown, false), (ate.Creature, ate.Bait, ate.Counted));
        Assert.Same(ate, Assert.Single(_hooked));

        Eating(Next);
        _w.Alive.Remove(Next);
        _w.Set(Dog, NativeTamingRuntime.StateEat, progress: 1, ate: true);
        Tick();
        _w.Set(Dog, Roaming, progress: 1, ate: true);
        Tick();
        Assert.Equal(2, Eaten.Count);
        Assert.Equal((Next, true), (Eaten[1].Bait, Eaten[1].Counted));
        Assert.Equal(2, _hooked.Count);
        Assert.Empty(_logged);
    }

    // Trial 5 'old': a mod destroyed the dog's bait 0.18 s into the meal. The game leaves its mark clear: no event at the look
    // that still finds the bait named, nor at the next one, when the game has let go of it (Roaming, no bait). The dog's next
    // meal, eaten to the end, is one event, for that bait.
    [Fact]
    public void A_bait_destroyed_mid_meal_gives_no_BaitEaten()
    {
        Eating(Thrown);
        Assert.True(_w.Destroy(Thrown));
        Tick();
        _w.Set(Dog, Roaming);
        Tick();
        Tick();
        Assert.Empty(_events);
        Assert.Empty(_hooked);

        Eating(Next);
        _w.Alive.Remove(Next);
        _w.Set(Dog, Roaming, ate: true);
        Tick();
        Assert.Equal(Next, Assert.Single(Eaten).Bait);
        Assert.Single(_hooked);
    }

    // A player in game loots the bait a dog with one step already is eating (the game's pickup destroys it: DestroyOnLoot,
    // docs/re/taming.md 11), between two looks; the game lets go of it at once. The watch does not ask how the bait was made,
    // so this is a thrown bait's pickup and a placed one's alike: no event, no hook call, no progress change.
    [Fact]
    public void A_player_pickup_mid_meal_gives_no_BaitEaten()
    {
        _w.Set(Dog, Roaming, progress: 1);
        Tick();
        _events.Clear();
        Eating(Thrown, progress: 1);
        Tick();
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming, progress: 1);
        Tick();
        Assert.Empty(_events);
        Assert.Empty(_hooked);
    }

    // A player walks up to a dog with one step, startles it (the world's LoseSomeProgress takes the step back) and picks its
    // bait up, between two looks. Only a rising progress counts a bait without the game's mark, and the mark is clear: the
    // startle is posted, no bait eaten.
    [Fact]
    public void A_startle_as_the_bait_is_picked_up_gives_no_BaitEaten()
    {
        _w.Set(Dog, Roaming, progress: 1);
        Tick();
        _events.Clear();
        Eating(Thrown, progress: 1);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Alert);
        Tick();
        var p = Assert.IsType<NativeTamingProgressEvent>(Assert.Single(_events));
        Assert.Equal((1, 0, NativeTamingCause.Startle), (p.Before, p.After, p.Cause));
        Assert.Empty(_hooked);
    }

    // The mark is read at the look that finds a meal's bait gone, once a meal: never while the animal eats or roams.
    [Fact]
    public void The_mark_is_read_once_a_meal_when_its_bait_went()
    {
        var reads = 0;
        NativeTamingRuntime.MealLayout = () =>
        {
            reads++;
            return new(0xb0, [NativeTamingTests.AteAt]);
        };
        Eating(Thrown);
        for (var i = 0; i < 20; i++) Tick();
        Assert.Equal(0, reads);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming, ate: true);
        for (var i = 0; i < 20; i++) Tick();
        Assert.Equal(1, reads);
        Assert.Equal(Thrown, Assert.Single(Eaten).Bait);
    }

    // Through a time nobody listens the watch keeps what it saw, and its first look after posts what changed meanwhile. A meal
    // the game finished then is posted late while its mark still says so; once the animal began another meal (a meal starts
    // with the mark clear) it is not. Never twice, and never a meal whose bait went away.
    [Fact]
    public void A_meal_finished_while_nobody_listened_is_posted_late_while_the_mark_holds()
    {
        var listening = true;
        NativeTamingRuntime.Listening = () => listening;
        Eating(Thrown);
        listening = false;
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming, ate: true);
        Tick();
        Assert.Empty(_events);
        listening = true;
        Tick();
        Tick();
        Assert.Equal(Thrown, Assert.Single(Eaten).Bait);

        Eating(Next);
        listening = false;
        _w.Alive.Remove(Next);
        _w.Set(Dog, Roaming, ate: true);                                   // eaten to the end, nobody listening
        Tick();
        var third = new EntityId(9003);
        _w.Alive.Add(third);
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: third.Value);       // and the next meal began
        Tick();
        listening = true;
        Tick();
        Assert.Single(Eaten);
        _w.Alive.Remove(third);
        _w.Set(Dog, Roaming, ate: true);
        Tick();
        Assert.Equal(new[] { Thrown, third }, Eaten.Select(x => x.Bait).ToArray());
        Assert.Equal(2, _hooked.Count);
    }

    // The step that tames the animal: its bait went with the step (the progress rose with it), so it is one counted event even
    // if the game's mark read clear then (no lab has read the mark across the farm transformation), and the tame follows.
    [Fact]
    public void The_step_that_tames_gives_its_BaitEaten_by_the_progress()
    {
        Eating(Thrown, progress: 1);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming, progress: 2);
        _w.Parts[(Dog, "IsTame")] = [1];
        Tick();
        var ate = Assert.Single(Eaten);
        Assert.Equal((Thrown, true), (ate.Bait, ate.Counted));
        Assert.Single(_events.OfType<NativeTamedEvent>());
        Assert.Empty(_logged);
    }

    // If two animals ate one bait, the one whose meal the game finished gets the event; the other's bait went away mid-meal.
    // The watch used to pay both.
    [Fact]
    public void Two_animals_on_one_bait_give_one_BaitEaten_for_the_one_that_finished_it()
    {
        var other = new EntityId(2043);
        _w.AddDog(other);
        for (var i = 0; i < 10; i++) Tick();                         // the wild animals are listed again: the baseline of it
        _w.Alive.Add(Thrown);
        _w.Set(other, NativeTamingRuntime.StateEat, bait: Thrown.Value);
        Eating(Thrown);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming, ate: true);
        _w.Set(other, Roaming);
        Tick();
        var ate = Assert.Single(Eaten);
        Assert.Equal((Dog, Thrown), (ate.Creature, ate.Bait));
    }

    // A build whose kiln.types cannot read the mark (no unique DynamicWildlife.hasFullyAtenFoodBait, or a shape of another size
    // than the animal's DynamicWildlife): taming.native stays on, and the watch reads as before, so a bait picked up or
    // destroyed mid-meal counts as eaten.
    [Fact]
    public void Where_the_mark_cannot_be_read_a_bait_gone_mid_meal_counts_as_before()
    {
        NativeTamingRuntime.MealLayout = () => new(0, [], "kiln.types has no unique keen::ecs::DynamicWildlife.hasFullyAtenFoodBait on this build");
        Eating(Thrown);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming);
        Tick();
        var ate = Assert.Single(Eaten);
        Assert.Equal((Thrown, false), (ate.Bait, ate.Counted));
        Assert.Single(_hooked);

        NativeTamingRuntime.MealLayout = () => new(0xa0, [NativeTamingTests.AteAt]);
        Eating(Next);
        Assert.True(_w.Destroy(Next));
        _w.Set(Dog, Roaming);
        Tick();
        Assert.Equal(new[] { Thrown, Next }, Eaten.Select(x => x.Bait).ToArray());
        Assert.True(NativeTaming.Available);
    }

    // ... and kiln.log says so once: which mark, why, and what the event then means.
    [Fact]
    public void Where_the_mark_cannot_be_read_kiln_log_says_so_once()
    {
        NativeTamingRuntime.MealLayout = () => new(0, [], "kiln.types has no unique keen::ecs::DynamicWildlife.hasFullyAtenFoodBait on this build");
        Eating(Thrown);
        _w.Alive.Remove(Thrown);
        _w.Set(Dog, Roaming);
        Tick();
        Eating(Next);
        _w.Alive.Remove(Next);
        _w.Set(Dog, Roaming, ate: true);
        Tick();
        Assert.Equal(2, Eaten.Count);
        var line = Assert.Single(_logged);
        Assert.Contains("hasFullyAtenFoodBait", line);
        Assert.Contains("kiln.types has no unique", line);
        Assert.Contains("mid-meal", line);
    }
}
