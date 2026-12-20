// SPDX-License-Identifier: MIT
// NativeTaming.PlaceBait offline (v1-bait; docs/re/taming.md 11): a bait counts as placed only when the animal's own sensor
// names that exact entity (DynamicWildlife.foodBaitEntityId); every other ending takes Kiln's bait back and answers none.
// The made-up world is NativeTamingTests.FakeWorld. What the game does is the lab (mods/tests/taming-flow-test, "tf bait*").
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]
public sealed class NativeBaitTests : IDisposable
{
    private static readonly Guid DogBait = Guid.Parse("21eb90be-0ff2-477d-a804-dee22e9a2623");
    private static readonly EntityId Dog = new(2042);
    private const byte Idle = 3, Roaming = 6, Pursue = 14, Eat = 15, Dead = 12;

    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private readonly NativeTamingTests.FakeWorld _w = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly List<string> _said = new();
    private readonly object _modA = new(), _modB = new();
    private object? _caller;
    private ulong _epoch = 1, _step;

    public NativeBaitTests()
    {
        Kiln.Backend.Current = new Backend();
        NativeTamingRuntime.Reset();
        NativeTamingTests.InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Available = () => true;
        NativeTamingRuntime.BaitProven = () => true;
        NativeTamingRuntime.Sink = _ => { };
        NativeTamingRuntime.Listening = () => false;   // the bait watch runs whether anyone listens to the events or not
        NativeBaitRuntime.Owner = () => _caller;
        NativeBaitRuntime.Epoch = () => _epoch;
        NativeBaitRuntime.Say = (_, line) => _said.Add(line);
        _caller = _modA;
        _w.At = new WorldPosition(10, 5, 20);
        _w.YawDeg = 90;   // facing +X
        _w.AddDog(Dog);
        _w.Set(Dog, Idle);
    }

    public void Dispose()
    {
        NativeTamingRuntime.Reset();
        Kiln.Backend.Current = _was;
    }

    // one look of the watch, after the game's clock moved on
    private void Step(double seconds = 0.5)
    {
        _w.Now += seconds;
        _step += 5;
        NativeTamingRuntime.Tick(_step);
    }

    private void Wait(double seconds)
    {
        for (var t = 0.0; t < seconds; t += 0.5) Step();
    }

    private static EntityId Placed(NativeTamingTests.FakeWorld w, int i = 0) => new(9001u + (uint)i);

    [Fact]
    public void It_lands_on_the_ground_in_front_and_counts_only_once_the_animal_names_it()
    {
        var t = NativeTaming.PlaceBait(Dog);
        var (template, at) = Assert.Single(_w.Spawned);
        Assert.Equal(DogBait, template);
        Assert.Equal(12.5, at.X, 3);
        Assert.Equal(20, at.Z, 3);
        Assert.Equal(4.6 + NativeBaitRuntime.Lift, at.Y, 3);      // on the ground below the spot, not at the animal's height
        var (from, down) = Assert.Single(_w.GroundAsked);
        Assert.True(from.Y > 5 && down > from.Y - 5);              // asked from above the animal's height, through it
        var guard = Assert.Single(_w.Protections);
        Assert.Equal(Placed(_w), guard.Bait);                      // its pickup is refused from the step it exists
        Assert.False(t.IsCompleted);                                // placed is not sensed

        Wait(3);
        Assert.False(t.IsCompleted);                                // nothing named it yet: still waiting, nothing taken back
        _w.Set(Dog, Idle, bait: Placed(_w).Value);                  // the game's own sensor chose exactly this entity
        Step();
        Assert.True(t.IsCompletedSuccessfully);
        Assert.Equal(Placed(_w), t.Result);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, guard.Disposed);
    }

    [Fact]
    public void An_explicit_spot_is_kept_as_given_and_one_the_animal_cannot_sense_places_nothing()
    {
        var spot = new WorldPosition(14, 5.2, 21);
        _ = NativeTaming.PlaceBait(Dog, spot);
        Assert.Equal(spot, Assert.Single(_w.Spawned).At);
        Assert.Empty(_w.GroundAsked);                               // the mod's spot is the mod's: no ground snap

        var far = new EntityId(2043);
        _w.AddDog(far);
        var t = NativeTaming.PlaceBait(far, new WorldPosition(30, 5, 20));   // 20 m: beyond its 8.5 m sensor
        Assert.True(t.IsCompletedSuccessfully);
        Assert.True(t.Result.IsNone);
        Assert.Single(_w.Spawned);
        Assert.Contains(_said, s => s.Contains("OutOfRange"));
    }

    [Fact]
    public void With_no_ground_no_pickup_refusal_or_a_refused_spawn_nothing_is_left()
    {
        _w.GroundY = null;
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        Assert.Contains(_said, s => s.Contains("NoGround"));
        _w.GroundY = 4.6;

        _w.ProtectWhy = "gameplay.objects is off";
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        Assert.Contains(_said, s => s.Contains("NoPickupGuard"));
        _w.ProtectWhy = null;
        Assert.Empty(_w.Spawned);                                   // neither spawned anything

        _w.SpawnWhy = "the engine refused";
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        Assert.Empty(_w.Protections);
        Assert.Contains(_said, s => s.Contains("SpawnRefused"));
    }

    [Fact]
    public void A_guard_that_fails_after_the_spawn_takes_the_bait_back_in_the_same_step()
    {
        _w.ProtectFailsAfterCheck = true;
        var t = NativeTaming.PlaceBait(Dog);
        Assert.True(t.IsCompletedSuccessfully);
        Assert.True(t.Result.IsNone);
        Assert.Equal([Placed(_w)], _w.Destroyed);                   // before any game program saw it
        Assert.DoesNotContain(Placed(_w), _w.Alive);
    }

    [Fact]
    public void Not_named_in_time_it_is_taken_back_and_answers_none()
    {
        var t = NativeTaming.PlaceBait(Dog);
        Wait(NativeBaitRuntime.SenseSeconds - 1);
        Assert.False(t.IsCompleted);                                // the window covers the game's 10 s between baits
        Wait(2);
        Assert.True(t.Result.IsNone);
        Assert.Equal([Placed(_w)], _w.Destroyed);
        Assert.Equal(1, _w.Protections[0].Disposed);
        Assert.Contains(_said, s => s.Contains("NotSensed"));
    }

    [Fact]
    public void Another_bait_named_first_is_no_success_for_ours()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.Alive.Add(new EntityId(777));
        _w.Set(Dog, Pursue, bait: 777);                             // a player's thrown bait won
        Step();
        Assert.True(t.Result.IsNone);                               // never credited to Kiln's bait
        Assert.Equal([Placed(_w)], _w.Destroyed);
        Assert.DoesNotContain(new EntityId(777), _w.Destroyed);     // theirs is untouched
        Assert.Contains(_said, s => s.Contains("OtherBait"));
    }

    [Fact]
    public void A_missing_or_changed_animal_takes_the_bait_back()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.Alive.Remove(Dog);
        _w.Parts.Remove((Dog, "DynamicWildlife"));
        Step();
        Assert.True(t.Result.IsNone);
        Assert.Equal([Placed(_w)], _w.Destroyed);
        Assert.Contains(_said, s => s.Contains("CreatureGone"));

        var other = new EntityId(2044);
        _w.AddDog(other);
        var t2 = NativeTaming.PlaceBait(other);
        _w.Parts[(other, "IsTame")] = new byte[1];                  // tamed meanwhile (another player's last step)
        Step();
        Assert.True(t2.Result.IsNone);
        Assert.Contains(_said, s => s.Contains("NoLongerWild"));
    }

    [Fact]
    public void A_bait_gone_before_it_was_named_is_no_success_and_nothing_is_destroyed_twice()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.Alive.Remove(Placed(_w));                                // destroyed by someone (a mod's Spawn.Destroy)
        Step();
        Assert.True(t.Result.IsNone);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(1, _w.Protections[0].Disposed);
        Assert.Contains(_said, s => s.Contains("BaitGone"));
    }

    [Fact]
    public void An_id_taken_again_by_another_entity_is_never_ours()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.Serials[Placed(_w)] = 555;                               // ours went; another entity got its id
        _w.Set(Dog, Idle, bait: Placed(_w).Value);                  // and the animal chose that other one
        Step();
        Assert.True(t.Result.IsNone);                               // no false success
        Assert.Empty(_w.Destroyed);                                 // and the other entity is not touched
        Assert.Contains(_said, s => s.Contains("BaitGone"));
    }

    [Fact]
    public void One_bait_at_a_time_and_only_for_an_animal_the_game_would_let_sense_one()
    {
        var first = NativeTaming.PlaceBait(Dog);
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);    // repeat while one waits: nothing more
        Assert.Single(_w.Spawned);
        Assert.Contains(_said, s => s.Contains("Pending"));
        Assert.False(first.IsCompleted);

        var busy = new EntityId(2045);
        _w.AddDog(busy);
        _w.Alive.Add(new EntityId(778));
        _w.Set(busy, Eat, bait: 778);                               // it eats a bait already: the game senses no other
        Assert.True(NativeTaming.PlaceBait(busy).Result.IsNone);
        Assert.Contains(_said, s => s.Contains("HasBait"));

        var done = new EntityId(2046);
        _w.AddDog(done);
        _w.Set(done, Roaming, progress: 2);                         // it has its steps: the game's sensor stops
        Assert.True(NativeTaming.PlaceBait(done).Result.IsNone);
        Assert.Contains(_said, s => s.Contains("Complete"));
        Assert.Single(_w.Spawned);

        var tame = new EntityId(2047);
        _w.AddDog(tame);
        _w.Parts[(tame, "IsTame")] = new byte[1];
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(tame); });
        var dead = new EntityId(2048);
        _w.AddDog(dead);
        _w.Set(dead, Dead);
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(dead); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = NativeTaming.PlaceBait(Dog, distance: 9); });
        _w.AddDog(new EntityId(7), tameable: false);
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(new EntityId(7)); });
        Assert.Single(_w.Spawned);
    }

    [Fact]
    public void Once_named_the_game_owns_it_until_it_is_eaten()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.Set(Dog, Pursue, bait: Placed(_w).Value);
        Step();
        Assert.Equal(Placed(_w), t.Result);
        _w.Set(Dog, Eat, bait: Placed(_w).Value);
        Wait(10);
        _w.Alive.Remove(Placed(_w));                                // the game's eat timer ran out: it destroyed the bait
        _w.Set(Dog, Roaming);
        Step();
        Assert.Empty(_w.Destroyed);                                 // nothing of Kiln's touched it
        Assert.Equal(1, _w.Protections[0].Disposed);                // the guard went with it
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void A_named_bait_the_animal_leaves_is_taken_back_later()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.Set(Dog, Pursue, bait: Placed(_w).Value);
        Step();
        Assert.Equal(Placed(_w), t.Result);
        _w.Set(Dog, Roaming);                                       // the path failed and it forgot the bait
        Wait(NativeBaitRuntime.AbandonSeconds - 1);
        Assert.Empty(_w.Destroyed);
        Wait(2);
        Assert.Equal([Placed(_w)], _w.Destroyed);                   // no Kiln bait is left lying, unpickable, for the session
        Assert.Equal(1, _w.Protections[0].Disposed);
        Assert.Contains(_said, s => s.Contains("Abandoned"));
    }

    [Fact]
    public void An_unloading_mod_takes_its_own_baits_back_and_no_other()
    {
        var waiting = NativeTaming.PlaceBait(Dog);
        var dog2 = new EntityId(2049);
        _w.AddDog(dog2);
        var named = NativeTaming.PlaceBait(dog2);
        _w.Set(dog2, Pursue, bait: Placed(_w, 1).Value);
        Step();
        Assert.Equal(Placed(_w, 1), named.Result);
        _caller = _modB;
        var dog3 = new EntityId(2050);
        _w.AddDog(dog3);
        var others = NativeTaming.PlaceBait(dog3);

        NativeBaitRuntime.Retire(_modA);
        Assert.True(waiting.Result.IsNone);
        Assert.Equal([Placed(_w), Placed(_w, 1)], _w.Destroyed.OrderBy(e => e.Value).ToList());
        Assert.False(others.IsCompleted);
        Assert.Equal(1, NativeBaitRuntime.Count);
    }

    [Fact]
    public void A_new_world_drops_the_old_world_s_baits_without_touching_entities()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _epoch = 2;
        Step();
        Assert.True(t.Result.IsNone);
        Assert.Empty(_w.Destroyed);                                 // its ids name nothing in the new world
        Assert.Equal(1, _w.Protections[0].Disposed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void The_lab_switch_needs_both_a_lab_server_and_its_file()
    {
        NativeTamingRuntime.Reset();
        var lab = false;
        var file = false;
        NativeBaitLab.LabServer = () => lab;
        NativeBaitLab.SwitchFile = () => file;
        Assert.False(NativeTamingRuntime.BaitProven());
        file = true;
        Assert.False(NativeTamingRuntime.BaitProven());             // the file alone never turns it on
        lab = true;
        file = false;
        Assert.False(NativeTamingRuntime.BaitProven());             // a lab server alone neither
        file = true;
        Assert.True(NativeTamingRuntime.BaitProven());
    }
}
