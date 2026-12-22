// SPDX-License-Identifier: MIT
// NativeTaming.PlaceBait offline (v1-bait; docs/re/taming.md 11): a bait counts as placed only when the animal's own sensor
// names that exact entity (DynamicWildlife.foodBaitEntityId); picked-up and adopted baits are left alone.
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
        public bool OnServerWorldThread { get; set; } = true;
    }

    private readonly Backend _backend = new();
    private readonly NativeTamingTests.FakeWorld _w = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly List<string> _said = new();
    private readonly object _modA = new(), _modB = new();
    private object? _caller;
    private ulong _epoch = 1, _step;

    public NativeBaitTests()
    {
        Kiln.Backend.Current = _backend;
        NativeTamingRuntime.Reset();
        NativeTamingTests.InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Available = () => true;
        NativeTamingRuntime.BaitOn = () => true;          // the row and the server world (NativeBaitSwitchOnTests)
        NativeBaitRuntime.Phase = () => ServerPhase.Running;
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

    // Inside a GameSystems.Hook callback the world is mid-step and a placement answers none (Kiln.Spawn warns about spawns
    // there). The reason PlaceBait logs then names the hook, not "the server or its entity identity service is unavailable"
    // while a server world runs and the row says available.
    [Fact]
    public void A_placement_in_a_system_hook_callback_logs_the_hook_as_its_reason()
    {
        var depth = typeof(GameSystems).GetField("_hookDepth",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        depth.SetValue(null, 1);   // [ThreadStatic]: this thread is in a hook callback
        try
        {
            Assert.False(new GameNativeTamingWorld().BaitReady(DogBait, out var why));
            Assert.Contains("GameSystems.Hook callback", why);
            Assert.DoesNotContain("unavailable", why);
        }
        finally { depth.SetValue(null, 0); }
    }

    // The row follows the session every 25 steps, and kiln.spawn's own spawn.world row too, so in a world's first steps the
    // row can still say on while kiln.spawn's world is not there yet (a host that went from one world straight into the
    // next). A placement then answers none, as documented, but logged "the server or its entity identity service is
    // unavailable" (review round 2). It now names the need that is off now.
    [Fact]
    public void A_placement_whose_world_is_not_there_yet_names_spawn_world_as_its_reason()
    {
        var phase = Lifecycle.Phase;
        Lifecycle.Phase = ServerPhase.Running;   // a server world runs; this process has no kiln.spawn world (Spawn.WorldRunning)
        try
        {
            Assert.False(new GameNativeTamingWorld().BaitReady(DogBait, out var why));
            Assert.StartsWith("spawn.world: the server world is not running yet", why);
        }
        finally { Lifecycle.Phase = phase; }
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

    // one server step of the service tick (60 a second), for the ground waits that act every step
    private void OneStep(double seconds = 1 / 60.0)
    {
        _w.Now += seconds;
        NativeTamingRuntime.Tick(++_step);
    }

    private void GroundNotThereYet(string reason = "NotLoaded")
    {
        _w.GroundY = null;
        _w.GroundWhy = reason;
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
        Assert.False(t.IsCompleted);                                // placed is not sensed

        Wait(3);
        Assert.False(t.IsCompleted);                                // nothing named it yet: still waiting, nothing taken back
        _w.Set(Dog, Idle, bait: Placed(_w).Value);                  // the game's own sensor chose exactly this entity
        Step();
        Assert.True(t.IsCompletedSuccessfully);
        Assert.Equal(Placed(_w), t.Result);
        Assert.Empty(_w.Destroyed);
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
    public void Missing_ground_or_template_and_spawn_refusals_leave_nothing()
    {
        _w.GroundY = null;
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        Assert.Contains(_said, s => s.Contains("NoGround"));
        _w.GroundY = 4.6;

        _w.Ready = false;
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        _w.Ready = true;
        Assert.Empty(_w.Spawned);

        _w.SpawnWhy = "the engine refused";
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        Assert.Contains(_said, s => s.Contains("SpawnRefused"));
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
    public void The_game_chooses_between_competing_requests_for_the_same_animal()
    {
        var first = NativeTaming.PlaceBait(Dog);
        var second = NativeTaming.PlaceBait(Dog, distance: 1);
        Assert.Equal(2, _w.Published.Count);
        _w.Set(Dog, Pursue, Placed(_w, 1).Value);
        Step();
        Assert.True(first.Result.IsNone);
        Assert.Equal(Placed(_w, 1), second.Result);
        Assert.Equal([Placed(_w)], _w.Destroyed);
    }

    [Fact]
    public void Only_a_wild_animal_with_steps_and_no_current_bait_can_sense_one()
    {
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
        Assert.Empty(_w.Spawned);

        var tame = new EntityId(2047);
        _w.AddDog(tame);
        _w.Parts[(tame, "IsTame")] = new byte[1];
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(tame); });
        var dead = new EntityId(2048);
        _w.AddDog(dead);
        _w.Set(dead, Dead);
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(dead); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = NativeTaming.PlaceBait(Dog, distance: -1); });
        _w.AddDog(new EntityId(7), tameable: false);
        Assert.Throws<ArgumentException>(() => { _ = NativeTaming.PlaceBait(new EntityId(7)); });
        Assert.Empty(_w.Spawned);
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
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void A_competing_animal_can_adopt_the_bait_without_crediting_our_animal()
    {
        var t = NativeTaming.PlaceBait(Dog);
        var other = new EntityId(2044);
        _w.AddDog(other);
        _w.Set(other, Eat, Placed(_w).Value);
        Step(16);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void An_unloading_mod_takes_only_its_own_pending_bait_back()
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
        Assert.Equal([Placed(_w)], _w.Destroyed);
        Assert.Contains(Placed(_w, 1), _w.Alive);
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
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    // A placement is made only in a running server world on its own thread; its cleanup may still touch the world at the
    // stop event (Stopping, on that thread), never after it (Idle, a new Booting) and never from another thread.
    [Fact]
    public void Only_the_server_world_s_own_thread_touches_a_bait_and_only_while_that_world_is_here()
    {
        var phase = ServerPhase.Running;
        NativeBaitRuntime.Phase = () => phase;
        Assert.True(NativeBaitRuntime.ServerWorld(running: true));
        _backend.OnServerWorldThread = false;                       // a host's UI or main thread
        Assert.False(NativeBaitRuntime.ServerWorld(running: true));
        Assert.False(NativeBaitRuntime.ServerWorld(running: false));
        _backend.OnServerWorldThread = true;
        phase = ServerPhase.Stopping;                               // the stop event, on the world's own thread
        Assert.False(NativeBaitRuntime.ServerWorld(running: true));
        Assert.True(NativeBaitRuntime.ServerWorld(running: false));
        foreach (var p in new[] { ServerPhase.Booting, ServerPhase.Starting, ServerPhase.Idle })
        {
            phase = p;
            Assert.False(NativeBaitRuntime.ServerWorld(running: true));
            Assert.False(NativeBaitRuntime.ServerWorld(running: false));
        }
    }

    [Theory]
    [InlineData(Dead, 0, 0.5)]
    [InlineData(Idle, 2, 0.5)]
    [InlineData(Pursue, 0, 16)]
    public void A_stale_bait_field_never_wins_after_death_completion_or_timeout(byte state, byte progress, double delay)
    {
        var pending = NativeTaming.PlaceBait(Dog);
        _w.Set(Dog, state, Placed(_w).Value, progress);
        Step(delay);
        Assert.True(pending.IsCompletedSuccessfully && pending.Result.IsNone);
        if (state == Dead) Assert.Equal([Placed(_w)], _w.Destroyed);
        else Assert.Empty(_w.Destroyed); // a living animal already named the bait
    }

    [Fact]
    public void A_private_favourite_must_not_come_from_a_shared_template_cache()
    {
        NativeTaming.Read(Dog);
        var second = new EntityId(2058);
        _w.AddDog(second, template: _w.Templates[Dog]);
        var other = Guid.NewGuid();
        _w.Fields[second]["Wildlife.tamingSetup.favoriteFood"] = other.ToString();
        _ = NativeTaming.PlaceBait(second);
        Assert.Equal(other, Assert.Single(_w.Spawned).Template);
    }

    [Fact]
    public void Pickup_before_selection_is_allowed_and_no_credit_or_second_destroy_follows()
    {
        var pending = NativeTaming.PlaceBait(Dog);
        _w.Alive.Remove(Placed(_w));
        _w.Set(Dog, Idle, Placed(_w).Value);
        Step();
        Assert.True(pending.IsCompletedSuccessfully && pending.Result.IsNone);
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void Failed_removal_is_retried_and_never_becomes_a_late_success()
    {
        var pending = NativeTaming.PlaceBait(Dog);
        _w.DestroyThrows = new InvalidOperationException("busy");
        Step(16);
        Assert.True(pending.IsCompletedSuccessfully && pending.Result.IsNone);
        Assert.Equal(1, NativeBaitRuntime.Count);
        _w.DestroyThrows = null;
        Step();
        Assert.Equal([Placed(_w)], _w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void Retirement_between_worlds_never_touches_a_reused_id()
    {
        var pending = NativeTaming.PlaceBait(Dog);
        ++_epoch;
        NativeBaitRuntime.Retire(_modA);
        Assert.True(pending.IsCompletedSuccessfully && pending.Result.IsNone);
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void Sensor_range_is_live_and_the_unused_distance_never_overrides_a_given_spot()
    {
        _w.Fields[Dog]["Wildlife.tamingSetup.foodBaitSensorRange"] = "10";
        _ = NativeTaming.PlaceBait(Dog, distance: 9);
        Assert.Equal(19, Assert.Single(_w.Spawned).At.X, 4);
        var spot = new WorldPosition(19.5, 5, 20);
        _ = NativeTaming.PlaceBait(Dog, spot, double.NaN);
        Assert.Equal(spot, _w.Spawned[1].At);
        Assert.True(NativeTaming.PlaceBait(Dog, distance: 11).Result.IsNone);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = NativeTaming.PlaceBait(Dog, distance: double.NaN); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = NativeTaming.PlaceBait(Dog, spot with { Y = double.PositiveInfinity }); });
        _w.YawDeg = null;
        Assert.True(NativeTaming.PlaceBait(Dog).Result.IsNone);
        Assert.Equal(2, _w.Published.Count);
    }

    [Theory]
    [InlineData("bait")]
    [InlineData("animal")]
    [InlineData("unload")]
    [InlineData("world")]
    [InlineData("throw")]
    [InlineData("pickup")]
    [InlineData("template")]
    [InlineData("favourite")]
    [InlineData("marker")]
    public void Publish_once_then_recheck_both_generations_even_when_spawn_times_are_identical(string change)
    {
        var pendingDuringPublish = 0;
        _w.OnPublish = b =>
        {
            pendingDuringPublish = NativeBaitRuntime.Count;
            switch (change)
            {
                case "marker": _w.Ready = false; break;
                case "bait": _w.Generations[b.Id] = 2; break; // serial intentionally unchanged
                case "animal": _w.Generations[Dog] = 2; break;
                case "world": ++_epoch; break;
                case "unload": NativeBaitRuntime.Retire(_modA); break;
                case "throw": throw new Exception("handler failed");
                case "pickup": _w.Alive.Remove(b.Id); break;
                case "template": _w.Templates[b.Id] = Guid.NewGuid(); break;
                case "favourite": _w.Fields[Dog]["Wildlife.tamingSetup.favoriteFood"] = Guid.NewGuid().ToString(); break;
            }
        };
        var t = NativeTaming.PlaceBait(Dog);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Equal(1, pendingDuringPublish);
        Assert.Equal(Placed(_w), Assert.Single(_w.Published).Id);
        Assert.Equal(0, NativeBaitRuntime.Count);
        if (change is "bait" or "world" or "pickup" or "template") Assert.Empty(_w.Destroyed);
        else Assert.Equal([Placed(_w)], _w.Destroyed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_real_spawn_notice_has_the_placing_mod_as_origin_and_can_retire_it_or_replace_the_body(bool retire)
    {
        var mod = HostAccess.CreateContext(new ModInfo("taming-flow-test", "lab", "1", "."), 123, ".");
        var before = ModContext.CurrentMod;
        var notices = new List<EntitySpawnedEvent>();
        using var subscription = Events.On<EntitySpawnedEvent>(e =>
        {
            notices.Add(e);
            if (retire) mod.Retire();
            else _w.Generations[e.Entity] = 2;
        });
        var spot = new WorldPosition(13, 5, 20);
        _w.OnPublish = b => new GameNativeTamingWorld().PublishBait(b, DogBait, spot);
        NativeBaitRuntime.Owner = () => ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            var t = NativeTaming.PlaceBait(Dog, spot);
            Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
            var e = Assert.Single(notices);
            Assert.Equal(mod.Info.Id, e.Origin);
            Assert.Equal(Placed(_w), e.Entity);
            Assert.Equal(DogBait, e.Template);
            Assert.Equal(spot, e.Position);
            Assert.Equal(retire ? 1 : 0, _w.Destroyed.Count);
            Assert.Equal(0, NativeBaitRuntime.Count);
            Assert.Same(mod, ModContext.CurrentMod);
        }
        finally
        {
            ModContext.CurrentMod = before;
            mod.Retire();
        }
    }

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 B20, C21): code Kiln runs for a mod as it unloads (the retired instance
    // on the thread) gets PlaceBait's checks and their throws (here an invalid distance), then places nothing, logged once:
    // 33.23 spawned the bait. Code of the gone mod with no mod on the thread (its own thread, a timer, an await) makes no
    // check and places nothing.
    [Fact]
    public void The_retired_instances_placement_gets_the_checks_and_then_places_nothing()
    {
        var old = HostAccess.CreateContext(new ModInfo("retired-bait", "retired-bait", "1", "."), 124, ".");
        var thrown = new List<string>();
        var answers = new List<string>();
        Kiln.TestKit.LateCalls.LateCall(old, () =>
        {
            try { _ = NativeTaming.PlaceBait(Dog, distance: -1); }
            catch (ArgumentOutOfRangeException e) { lock (thrown) thrown.Add(e.ParamName ?? ""); }
            var t = NativeTaming.PlaceBait(Dog);
            lock (answers) answers.Add($"{t.IsCompletedSuccessfully} {t.Result.IsNone}");
        }, () => (_w.Spawned.Count, NativeBaitRuntime.Count));
        Assert.Equal(["distance", "distance"], thrown);  // the retired instance, on the tick and on a worker
        Assert.Equal(["True True", "True True", "True True"], answers);
        Assert.Empty(_w.Spawned);
    }

    [Fact]
    public void Zero_generation_is_not_an_animal_identity_even_when_the_read_succeeded()
    {
        _w.Generations[Dog] = 0;
        var result = NativeTaming.PlaceBait(Dog);
        Assert.True(result.IsCompletedSuccessfully && result.Result.IsNone);
        Assert.Empty(_w.Spawned);
    }

    [Fact]
    public void Zero_generation_is_never_published_or_kept_for_later_removal_by_serial()
    {
        _w.Generations[Placed(_w)] = 0;
        var result = NativeTaming.PlaceBait(Dog);
        Assert.True(result.IsCompletedSuccessfully && result.Result.IsNone);
        Assert.Empty(_w.Published);
        Assert.Equal([Placed(_w)], _w.Destroyed); // rollback before any callback
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_body_no_longer_transient_is_neither_credited_nor_destroyed(bool inHandler)
    {
        void MakePersistent(EntityRef bait) => _w.Parts.Remove((bait.Id, "DoNotSave"));
        if (inHandler) _w.OnPublish = MakePersistent;
        var result = NativeTaming.PlaceBait(Dog);
        if (!inHandler)
        {
            _w.RejectDestroy = true;
            Step(16);
            Assert.Equal(1, NativeBaitRuntime.Count);
            MakePersistent(Assert.Single(_w.Published));
            _w.RejectDestroy = false;
        }
        Step();
        Assert.True(result.IsCompletedSuccessfully && result.Result.IsNone);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void A_failed_cleanup_cannot_reach_another_native_session_with_matching_stamps()
    {
        var task = NativeTaming.PlaceBait(Dog);
        _w.RejectDestroy = true;
        Step(16);
        Assert.True(task.IsCompletedSuccessfully && task.Result.IsNone);
        _w.RejectDestroy = false;
        ++_w.NativeSession;
        Step();
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void Unknown_identity_during_cleanup_never_downgrades_to_a_bare_id()
    {
        var t = NativeTaming.PlaceBait(Dog);
        _w.FailLookup = true;
        Step();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(1, NativeBaitRuntime.Count);
        _w.FailLookup = false;
        _w.Generations[Placed(_w)] = 2;
        Step();
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void Unavailable_support_and_false_destroy_do_not_lose_the_pending_identity()
    {
        var t = NativeTaming.PlaceBait(Dog);
        NativeTamingRuntime.Available = () => false;
        _w.RejectDestroy = true;
        Step();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Equal(1, NativeBaitRuntime.Count);
        _w.RejectDestroy = false;
        _w.Set(Dog, Pursue, Placed(_w).Value);
        Step();
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void Reset_settles_outstanding_calls_and_cannot_destroy_in_the_next_world()
    {
        var t = NativeTaming.PlaceBait(Dog);
        NativeTamingRuntime.Reset();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void An_unreadable_live_competitor_prevents_cleanup_until_its_claim_is_known()
    {
        var other = new EntityId(2055);
        _w.AddDog(other);
        var t = NativeTaming.PlaceBait(Dog);
        _w.Parts[(other, "DynamicWildlife")] = new byte[1];
        Step(16);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Equal(1, NativeBaitRuntime.Count);
        Assert.Empty(_w.Destroyed);
        _w.Parts[(other, "DynamicWildlife")] = new byte[NativeTamingRuntime.DynamicSize];
        _w.Set(other, Eat, Placed(_w).Value);
        Step();
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_missing_serial_cannot_succeed_or_let_cleanup_destroy_a_replacement(bool replace)
    {
        _w.NoSerial = true;
        _w.OnPublish = b => { if (replace) _w.Generations[b.Id] = 2; };
        var t = NativeTaming.PlaceBait(Dog);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Single(_w.Published);
        Assert.Equal(replace ? 0 : 1, _w.Destroyed.Count);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }

    [Fact]
    public void A_successful_bait_has_no_observation_deadline_or_unload_cleanup()
    {
        var t = NativeTaming.PlaceBait(Dog, distance: 8.25);
        _w.Set(Dog, Pursue, Placed(_w).Value);
        Step();
        Assert.True(t.IsCompletedSuccessfully && t.Result == Placed(_w));
        _w.Set(Dog, Idle);
        Wait(45);
        NativeBaitRuntime.Retire(_modA);
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void A_ground_hit_over_four_metres_below_the_dog_can_still_be_in_its_sensor()
    {
        _w.GroundY = -1;
        _ = NativeTaming.PlaceBait(Dog, distance: 1);
        Assert.Equal(-1 + NativeBaitRuntime.Lift, Assert.Single(_w.Spawned).At.Y, 3);
    }

    // A late call (code of a mod after it was gone) places no bait. Here a boot author whose OnBoot ended: its context still
    // reads as live to the placement's own check, so a bait was placed for a mod that nothing would ever unload.
    [Fact]
    public void A_late_call_of_a_boot_author_whose_OnBoot_ended_places_no_bait()
    {
        var mod = HostAccess.CreateContext(new ModInfo("taming-late-boot", "lab", "1", "."), 125, ".");
        mod.EndBoot();
        NativeBaitRuntime.Owner = () => ModContext.CurrentMod;
        var before = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            var t = NativeTaming.PlaceBait(Dog, new WorldPosition(13, 5, 20));
            Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        }
        finally { ModContext.CurrentMod = before; }
        Assert.Empty(_w.Spawned);
        Assert.Equal(0, NativeBaitRuntime.Count);
        Assert.Equal(0, mod.RetiringHandlers);
    }

    // A placement whose mod is gone by the time it is kept (its unload began while the bait was spawned) subscribed a
    // cleanup that never ran and stayed pending. It ends at once now, and its unclaimed bait goes.
    [Fact]
    public void A_placement_whose_mod_is_gone_by_the_time_it_is_kept_ends_at_once_and_subscribes_nothing()
    {
        var mod = HostAccess.CreateContext(new ModInfo("taming-gone-bait", "lab", "1", "."), 126, ".");
        mod.EndBoot();  // gone, yet live to Place's first check: the window a racing unload opens
        var state = NativeTamingRuntime.Read(Dog, placement: true)!;
        var t = NativeBaitRuntime.Place(mod, state, new WorldPosition(13, 5, 20), 0);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Equal(0, mod.RetiringHandlers);
        Assert.Equal(0, NativeBaitRuntime.Count);
        Assert.Equal(Placed(_w), Assert.Single(_w.Destroyed));
    }

    // kiln#387's client pass: a ground ray at a spot nothing has read yet answers NotLoaded, even 10 m from the player, and
    // the same spot has ground two or three steps later. A placement whose ray answers that, or that the step's ray budget
    // stopped, casts it again once a step for up to a second; a first ray that hits still places in the same step.
    [Theory]
    [InlineData("NotLoaded")]
    [InlineData("BudgetExceeded")]
    [InlineData("FrameBudget")]
    public void A_ground_ray_without_data_yet_is_cast_again_in_the_next_steps_and_places_once_it_hits(string reason)
    {
        GroundNotThereYet(reason);
        var t = NativeTaming.PlaceBait(Dog);
        Assert.False(t.IsCompleted);                                // waiting for the ground, not refused
        Assert.Empty(_w.Spawned);
        NativeTamingRuntime.Tick(_step);                            // the step of the call: its ray is spent
        Assert.Single(_w.GroundAsked);
        OneStep();
        Assert.Equal(2, _w.GroundAsked.Count);                      // one ray in each step
        Assert.False(t.IsCompleted);
        Assert.Equal(1, NativeBaitRuntime.Waiting);

        _w.GroundY = 4.6;                                           // the data came
        OneStep();
        Assert.Equal(3, _w.GroundAsked.Count);
        var (template, at) = Assert.Single(_w.Spawned);
        Assert.Equal(DogBait, template);
        Assert.Equal(12.5, at.X, 3);
        Assert.Equal(4.6 + NativeBaitRuntime.Lift, at.Y, 3);
        Assert.Equal(0, NativeBaitRuntime.Waiting);
        Assert.False(t.IsCompleted);                                // placed is not sensed, as after a first ray that hits

        _w.Set(Dog, Pursue, bait: Placed(_w).Value);
        for (var i = 0; i < 5; i++) OneStep();                      // the watch looks every 5th step
        Assert.Equal(Placed(_w), t.Result);
        Assert.Equal(3, _w.GroundAsked.Count);
    }

    [Theory]
    [InlineData("OutOfGrid")]
    [InlineData("WorldNotReady")]
    [InlineData("no ground within 10 m below")]
    public void Any_other_ground_miss_still_answers_at_once(string reason)
    {
        GroundNotThereYet(reason);
        var t = NativeTaming.PlaceBait(Dog);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Contains(_said, s => s == "NoGround: " + reason);
        OneStep();
        Assert.Single(_w.GroundAsked);
        Assert.Equal(0, NativeBaitRuntime.Waiting);
    }

    [Fact]
    public void Ground_that_stays_unloaded_answers_no_ground_after_a_second_and_casts_no_more()
    {
        GroundNotThereYet();
        var t = NativeTaming.PlaceBait(Dog);
        for (var i = 0; i < 50; i++) OneStep();                     // 50 steps at 60 a second: inside the second
        Assert.False(t.IsCompleted);
        Assert.Equal(51, _w.GroundAsked.Count);
        for (var i = 0; i < 12; i++) OneStep();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Contains(_said, s => s.StartsWith("NoGround: NotLoaded"));
        var rays = _w.GroundAsked.Count;
        Assert.InRange(rays, 60, 62);                               // about a second of steps, never more
        OneStep();
        Assert.Equal(rays, _w.GroundAsked.Count);
        Assert.Empty(_w.Spawned);
        Assert.Equal(0, NativeBaitRuntime.Waiting);
    }

    [Fact]
    public void A_later_ray_aims_from_where_the_animal_is_then()
    {
        GroundNotThereYet();
        var t = NativeTaming.PlaceBait(Dog);
        _w.At = new WorldPosition(30, 6, 40);                       // it walked on
        _w.YawDeg = 0;                                              // and turned to +Z
        _w.GroundY = 5.2;
        OneStep();
        var (_, at) = Assert.Single(_w.Spawned);
        Assert.Equal(30, at.X, 3);
        Assert.Equal(42.5, at.Z, 3);
        Assert.Equal(5.2 + NativeBaitRuntime.Lift, at.Y, 3);
        Assert.False(t.IsCompleted);
    }

    // Before each new ray the call's own checks are made again: the mod, the world, the same animal (its incarnation), no
    // bait chosen meanwhile, steps still to make, placement still on. Any change ends the wait with none and no ray.
    [Theory]
    [InlineData("unload", "Unloaded")]
    [InlineData("world", "WorldEnded")]
    [InlineData("stopping", "WorldEnded")]
    [InlineData("off", "Unavailable")]
    [InlineData("gone", "CreatureGone")]
    [InlineData("replaced", "CreatureGone")]
    [InlineData("bait", "HasBait")]
    [InlineData("tamed", "NoLongerWild")]
    [InlineData("complete", "Complete")]
    public void A_wait_ends_with_none_and_no_ray_when_the_mod_the_world_or_the_animal_changed(string change, string word)
    {
        GroundNotThereYet();
        var t = NativeTaming.PlaceBait(Dog);
        switch (change)
        {
            case "unload": NativeBaitRuntime.Retire(_modA); break;
            case "world": ++_epoch; break;
            case "stopping": NativeBaitRuntime.Phase = () => ServerPhase.Stopping; break;
            case "off": NativeTamingRuntime.BaitOn = () => false; break;
            case "gone": _w.Alive.Remove(Dog); _w.Parts.Remove((Dog, "DynamicWildlife")); break;
            case "replaced": _w.Generations[Dog] = 2; break;          // another animal under the same id
            case "bait": _w.Alive.Add(new EntityId(777)); _w.Set(Dog, Pursue, bait: 777); break;
            case "tamed": _w.Parts[(Dog, "IsTame")] = new byte[1]; break;
            case "complete": _w.Set(Dog, Roaming, progress: 2); break;
        }
        _w.GroundY = 4.6;                                           // the ground is there now: a ray would place
        OneStep();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Single(_w.GroundAsked);                              // no ray after the change
        Assert.Empty(_w.Spawned);
        Assert.Contains(_said, s => s.StartsWith(word));
        Assert.Equal(0, NativeBaitRuntime.Waiting);
    }

    // A host that leaves for another world: the next world's steps may count from the start again. The wait still ends at
    // that world's first tick, not once the count passes the old world's.
    [Fact]
    public void A_wait_ends_in_the_next_world_even_when_its_step_count_starts_again()
    {
        for (var i = 0; i < 40; i++) OneStep();
        GroundNotThereYet();
        var t = NativeTaming.PlaceBait(Dog);
        ++_epoch;
        _step = 0;
        OneStep();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Contains(_said, s => s.StartsWith("WorldEnded"));
        Assert.Equal(0, NativeBaitRuntime.Waiting);
    }

    // The later rays run in Kiln's service tick, yet for the mod that placed the bait: its ray budget, and its id as the
    // Origin of the EntitySpawnedEvent. Whatever ran the tick is put back.
    [Fact]
    public void A_bait_placed_by_a_later_ray_is_the_placing_mods_own()
    {
        var mod = HostAccess.CreateContext(new ModInfo("taming-ground-origin", "lab", "1", "."), 129, ".");
        var other = HostAccess.CreateContext(new ModInfo("taming-other", "lab", "1", "."), 130, ".");
        GroundNotThereYet();
        var state = NativeTamingRuntime.Read(Dog, placement: true)!;
        var before = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = mod;
            _ = NativeBaitRuntime.Place(mod, state, null, 2.5);
            ModContext.CurrentMod = other;
            OneStep();
            _w.GroundY = 4.6;
            OneStep();
            Assert.Same(other, ModContext.CurrentMod);
        }
        finally { ModContext.CurrentMod = before; }
        Assert.Equal(["ray", "ray", "ray", "spawn", "publish"], _w.RanFor.Select(r => r.Call));
        Assert.All(_w.RanFor, r => Assert.Equal("taming-ground-origin", r.Mod));
        mod.Retire();
        other.Retire();
    }

    [Fact]
    public void A_mod_that_unloads_while_it_waits_places_nothing_and_gets_none()
    {
        var mod = HostAccess.CreateContext(new ModInfo("taming-ground-wait", "lab", "1", "."), 127, ".");
        GroundNotThereYet();
        var state = NativeTamingRuntime.Read(Dog, placement: true)!;
        var t = NativeBaitRuntime.Place(mod, state, null, 2.5);
        Assert.False(t.IsCompleted);
        Assert.Equal(1, mod.RetiringHandlers);
        mod.Retire();
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        _w.GroundY = 4.6;
        OneStep();
        Assert.Single(_w.GroundAsked);
        Assert.Empty(_w.Spawned);
        Assert.Equal(0, NativeBaitRuntime.Waiting);
    }

    [Fact]
    public void A_wait_for_a_mod_already_gone_ends_at_once_and_subscribes_nothing()
    {
        var mod = HostAccess.CreateContext(new ModInfo("taming-gone-wait", "lab", "1", "."), 128, ".");
        mod.EndBoot();  // gone, yet live to Place's first check: the window a racing unload opens
        GroundNotThereYet();
        var state = NativeTamingRuntime.Read(Dog, placement: true)!;
        var t = NativeBaitRuntime.Place(mod, state, null, 2.5);
        Assert.True(t.IsCompletedSuccessfully && t.Result.IsNone);
        Assert.Equal(0, mod.RetiringHandlers);
        Assert.Equal(0, NativeBaitRuntime.Waiting);
    }
}
