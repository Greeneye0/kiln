// SPDX-License-Identifier: MIT
// TAME-2: who made a native step, and the hooks of a mod's creature. The game keeps no owner, but while a step happens its
// own state names the petting player (docs/re/taming.md 9): the guest whose acceptance of the animal's offer is new, and the
// player whose interaction sequence has the animal as its host (the game's SyncedSequenceEvent names that player as the one
// who triggered the animal's pet sequence). The watch reads both while the animal eats, and gives a counted step to the
// petter it saw within 10 s; a mod's PetStep for a player is that player's. NativeTaming.Hook routes a creature's events to
// the mod that hooks it (a creature block's id, or a creatures registry id or prefix), and its Tamed answer decides whether
// the game's farm animal stays.
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]   // Backend.Current and the runtimes' seams are process-wide
public sealed class NativeAttributionTests : IDisposable
{
    private static readonly EntityId Dog = new(2042);
    private static readonly EntityId Bot = new(16), Other = new(17);
    private static readonly PlayerRef BotRef = new(76561198000000016, Guid.Parse("00000000-0000-0000-0000-000000000016"), new EntityRef(Bot, 1));
    private static readonly PlayerRef OtherRef = new(76561198000000017, Guid.Parse("00000000-0000-0000-0000-000000000017"), new EntityRef(Other, 1));

    private sealed class Backend : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
        // a dedicated server's tick, or a hosted world's own thread; a game client's menu and a joined game are not
        public bool OnServerWorldThread { get; set; } = true;
    }

    private readonly Backend _backend = new();
    private readonly NativeTamingTests.FakeWorld _w = new();
    private readonly List<KilnEvent> _events = new();
    private readonly List<string> _logged = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private bool _observe = true;
    private ulong _step;

    public NativeAttributionTests()
    {
        Kiln.Backend.Current = _backend;
        NativeTamingRuntime.Reset();
        NativeTamingTests.InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Available = () => true;
        NativeTamingRuntime.Observing = () => _observe;
        NativeTamingRuntime.Sink = _events.Add;
        NativeTamingRuntime.Listening = () => true;
        NativeTamingRuntime.Log = _logged.Add;
        _w.AddDog(Dog);
        _w.Ids[Dog] = "game:animal_wildlife_dog_05_white_ag2";
        _w.InGame.Add((Bot, BotRef));
        _w.InGame.Add((Other, OtherRef));
        Tick();   // the watch sees the dog for the first time
    }

    public void Dispose()
    {
        NativeTamingRuntime.Reset();
        Kiln.Backend.Current = _was;
    }

    private void Tick(double seconds = 0.25)
    {
        _w.Now += seconds;
        _step += 5;
        NativeTamingRuntime.Tick(_step);
    }

    private void Actor(EntityId player, EntityId host, byte type = 0)
    {
        var a = new byte[NativeTamingRuntime.ActorSize];
        BinaryPrimitives.WriteUInt64LittleEndian(a.AsSpan(NativeTamingRuntime.ActorHost), host.Value);
        a[NativeTamingRuntime.ActorHostType] = type;
        _w.Parts[(player, "Actor")] = a;
    }

    private void Accepted(EntityId guest, long at, EntityId? animal = null)
    {
        var o = new byte[NativeTamingRuntime.OfferSize];
        BinaryPrimitives.WriteInt64LittleEndian(o.AsSpan(NativeTamingRuntime.OfferAcceptTime), at);
        BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(NativeTamingRuntime.OfferGuest), guest.Value);
        _w.Parts[(animal ?? Dog, "InteractionOfferRuntime")] = o;
    }

    private NativeTamingProgressEvent Step(byte progress)
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 0, progress: progress);
        _events.Clear();
        Tick();
        return Assert.Single(_events.OfType<NativeTamingProgressEvent>());
    }

    [Fact]
    public void The_player_whose_interaction_host_is_the_eating_animal_made_the_step()
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Actor(Other, new EntityId(999));   // petting something else
        Actor(Bot, Dog);
        Tick();
        var ev = Step(1);
        Assert.Equal((NativeTamingCause.Step, (PlayerRef?)BotRef, "game:animal_wildlife_dog_05_white_ag2"), (ev.Cause, ev.By, ev.CreatureId));
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.LastStepBy);
    }

    [Fact]
    public void The_guest_whose_acceptance_of_its_offer_is_new_made_the_step()
    {
        Accepted(Other, 1_000);            // an old acceptance, seen before the eating
        Tick();
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Tick();
        Accepted(Bot, 2_000);              // the bot accepts the pet offer while it eats
        Tick();
        Assert.Equal((PlayerRef?)BotRef, Step(1).By);
    }

    [Fact]
    public void A_mod_s_PetStep_for_a_player_is_that_player_s_step()
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Tick();
        var r = NativeTaming.PetStep(Dog, OtherRef);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal((PlayerRef?)OtherRef, Step(1).By);
        Assert.Throws<ArgumentException>(() => NativeTaming.PetStep(Dog, PlayerRef.None));
    }

    [Fact]
    public void No_petter_seen_in_the_last_10_seconds_or_the_observation_off_is_nobody()
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Actor(Bot, Dog);
        Tick();
        Actor(Bot, EntityId.None);
        Tick(11);
        Assert.Null(Step(1).By);
        _observe = false;
        Actor(Bot, Dog);
        Tick();
        Assert.Null(Step(2).By);
    }

    [Fact]
    public void A_petting_counts_once_the_next_step_needs_its_own()
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Actor(Bot, Dog);
        Tick();
        Actor(Bot, EntityId.None);
        Assert.Equal((PlayerRef?)BotRef, Step(1).By);
        Assert.Null(Step(2).By);           // nobody petted for this one
    }

    [Fact]
    public void The_tame_names_who_made_its_last_step_and_everyone_who_made_one()
    {
        _w.AddDog(Dog, steps: 2);
        Tick();
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Actor(Other, Dog);
        Tick();
        Step(1);
        Actor(Other, EntityId.None);
        Actor(Bot, Dog);
        Tick();
        Step(2);
        _w.Parts[(Dog, "IsTame")] = [1];
        _events.Clear();
        Tick();
        var tamed = Assert.Single(_events.OfType<NativeTamedEvent>());
        Assert.Equal(((PlayerRef?)BotRef, "game:animal_wildlife_dog_05_white_ag2"), (tamed.TamedBy, tamed.CreatureId));
        Assert.Equal([OtherRef, BotRef], tamed.StepsBy);
        Assert.Equal((PlayerRef?)BotRef, NativeTaming.Read(Dog)!.TamedBy);
    }

    // ---- the watch on its own thread (33.24's 63657af860; 1.0 has the per-world tests below) ----

    // A game client runs Kiln's service tick in its main menu (the UI thread) and in a joined game (the main thread), where
    // kiln.world answers WRONG_THREAD. With a mod listening to the native taming events, the watch called World.Find there
    // every 5 steps and kiln.log showed "kiln service tick 'kiln.taming' threw" at Error level. The watch reads the world on
    // the server world's thread only: a dedicated server's tick, a hosted world's own thread.
    [Fact]
    public void The_watch_reads_no_world_off_the_server_world_s_thread()
    {
        _backend.OnServerWorldThread = false;                         // the menu's UI thread, a joined game's main thread
        _w.FindThrows = new InvalidOperationException("World.Find(DynamicWildlife): wrong thread (game state is tick-thread only)");
        var finds = _w.Finds;
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77, progress: 1);
        for (var i = 0; i < 12; i++) Tick();                          // 60 steps: a list was due
        Assert.Equal(finds, _w.Finds);
        Assert.Empty(_events);

        _backend.OnServerWorldThread = true;                          // a world this game hosts, on its own thread
        _w.FindThrows = null;
        Tick();
        Assert.Equal(finds + 1, _w.Finds);
    }

    // ---- hooks of a mod's creature ----

    // A host leaves its world and hosts another one, or the same one again, in the same process: entity ids start over. The
    // watch kept the first world's state, so an animal of the second world with a reused id was read against the old one: a
    // step, a bait eaten, a tame (and a hook's Remove took the second world's pet), and NativeTaming.Read named the first
    // world's petter (review round 1). The watch starts anew with each server world (Lifecycle.ServerSession).
    [Fact]
    public void A_new_hosted_world_starts_the_watch_anew()
    {
        ulong world = 1;
        NativeBaitRuntime.Epoch = () => world;
        using var h = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        Tick();                                                       // world 1: the dog's first sight
        _w.Alive.Add(new EntityId(9001));
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 9001);
        NativeTamingRuntime.Petted(Dog, BotRef);                      // a mod's PetStep for the bot
        Tick();
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 9001, progress: 1);
        Tick();
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.LastStepBy);
        NativeTamingRuntime.Petted(Dog, OtherRef);                    // a PetStep for the other player, no step from it yet
        _events.Clear();

        world = 2;                                                    // the host closes it and hosts another world
        _w.Alive.Remove(new EntityId(9001));                          // there 2042 is a tamed farm animal, its steps done
        _w.Set(Dog, 0, progress: 2);
        _w.Parts[(Dog, "IsTame")] = [1];
        for (var i = 0; i < 12; i++) Tick();                          // the watch's own looks, no mod's read before them
        Assert.Empty(_events);
        Assert.Empty(_w.Destroyed);
        Assert.Null(NativeTaming.Read(Dog)!.LastStepBy);

        _w.Set(Dog, 0, progress: 1);                                  // world 2's own changes are watched as before
        Tick();
        var ev = Assert.IsType<NativeTamingProgressEvent>(Assert.Single(_events));
        Assert.Equal((2, 1, NativeTamingCause.Other, (PlayerRef?)null), (ev.Before, ev.After, ev.Cause, ev.By));
    }

    // A mod's NativeTaming.Read in a new world before the watch's first look there: the id is another animal's, so the
    // first world's petter is not its last step's player.
    [Fact]
    public void A_read_in_a_new_hosted_world_names_nobody_of_the_last_one()
    {
        ulong world = 1;
        NativeBaitRuntime.Epoch = () => world;
        Tick();                                                       // world 1
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        NativeTamingRuntime.Petted(Dog, BotRef);                      // a mod's PetStep for the bot
        Tick();
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77, progress: 1);
        Tick();
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.LastStepBy);

        world = 2;                                                    // the host closes it and hosts another world
        Assert.Null(NativeTaming.Read(Dog)!.LastStepBy);              // no look of the watch in world 2 yet
    }

    [Fact]
    public void A_hook_on_a_creature_gets_its_steps_and_decides_what_becomes_of_the_tamed_animal()
    {
        var fox = new EntityId(3000);
        _w.AddDog(fox);
        _w.Ids[fox] = "my-mod:fox";        // a mod's creature block on a tameable body
        var seen = new List<NativeTamingProgressEvent>();
        using var h = NativeTaming.Hook("my-mod:fox", new NativeTamingHook { Progress = seen.Add, Tamed = _ => NativeTamedOutcome.Remove });
        for (var i = 0; i < 10; i++) Tick();   // the watch lists the wild animals again every 50 steps
        _w.Set(fox, NativeTamingRuntime.StateEat, bait: 77);
        Actor(Bot, fox);
        Tick();
        _w.Set(fox, NativeTamingRuntime.StateEat, bait: 0, progress: 1);
        Tick();
        var ev = Assert.Single(seen);
        Assert.Equal(("my-mod:fox", (PlayerRef?)BotRef), (ev.CreatureId, ev.By));
        Assert.Equal("my-mod:fox", NativeTaming.Read(fox)!.CreatureId);
        _w.Parts[(fox, "IsTame")] = [1];
        Tick();
        Assert.Equal([fox], _w.Destroyed);
    }

    [Fact]
    public void Without_a_hook_or_with_one_that_throws_the_farm_animal_stays()
    {
        using var h = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook { Tamed = _ => throw new InvalidOperationException("boom") });
        _w.Parts[(Dog, "IsTame")] = [1];
        Tick();
        Assert.Single(_events.OfType<NativeTamedEvent>());
        Assert.Empty(_w.Destroyed);
        Assert.Contains(_logged, l => l.Contains("boom"));
    }

    [Fact]
    public void An_exact_id_wins_over_a_prefix_one_hook_per_id_and_a_disposed_hook_is_gone()
    {
        var calls = new List<string>();
        using var prefix = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Progress = _ => calls.Add("prefix") });
        var exact = NativeTaming.Hook("game:animal_wildlife_dog_05_white_ag2", new NativeTamingHook { Progress = _ => calls.Add("exact") });
        Assert.Throws<InvalidOperationException>(() => NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook()));
        Step(1);
        exact.Dispose();
        Step(2);
        Assert.Equal(["exact", "prefix"], calls);
    }

    [Theory]
    [InlineData("Game:Dog")]
    [InlineData("dog")]
    [InlineData("game:a*b")]
    public void A_hook_names_a_creature_id(string id) =>
        Assert.Throws<ArgumentException>(() => NativeTaming.Hook(id, new NativeTamingHook()));

    // ---- review of TAME-2 ----

    // PetStep for a player names who made the step, and the step is credited to them (TamedBy, a mod's reward). A mod
    // could name anyone: a player who left, one who never joined (a made-up PlayerRef). A step is made only for a player
    // who is in game now; another is refused (OwnerOffline, as Taming says of a player not in game) and nothing is played.
    [Fact]
    public void PetStep_for_a_player_who_is_not_in_game_is_refused_and_nothing_is_played()
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Tick();
        var made = new PlayerRef(76561198000000099, Guid.Parse("00000000-0000-0000-0000-000000000099"), new EntityRef(new EntityId(99), 1));
        var r = NativeTaming.PetStep(Dog, made);
        Assert.False(r.Ok);
        Assert.StartsWith("OwnerOffline", r.Reason);
        _w.InGame.RemoveAll(x => x.Player == OtherRef);          // Other left
        Assert.StartsWith("OwnerOffline", NativeTaming.PetStep(Dog, OtherRef).Reason);
        Assert.Empty(_w.Played);
        // the bot, named by an older session entity of theirs: the step is theirs as they are in game now
        Assert.True(NativeTaming.PetStep(Dog, BotRef with { Entity = new EntityRef(new EntityId(55), 9) }).Ok);
        Assert.Equal((PlayerRef?)BotRef, Step(1).By);
    }

    // A mod's PetStep for a player needs nothing of the game's state to say who made the step: it names them even where
    // Kiln reads no petter of its own (taming.native_observe off: taming.native_flow did not resolve on a build).
    [Fact]
    public void PetStep_for_a_player_names_them_where_the_game_s_own_state_is_not_read()
    {
        _observe = false;
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Tick();
        Assert.True(NativeTaming.PetStep(Dog, OtherRef).Ok);
        Assert.Equal((PlayerRef?)OtherRef, Step(1).By);
    }

    // The pet offer exists only while the animal eats (docs/re/taming.md 9.2), so an acceptance of its offer from before
    // the eating (an earlier petting, minutes ago) is no petting of a step now. The watch's first look at an eating animal
    // took the old acceptance it had never seen for a new one: a step with no player (a mod's PetStep(creature), a raw
    // progress write) within 10 s went to that old guest.
    [Fact]
    public void An_acceptance_from_before_the_eating_names_no_one()
    {
        Accepted(Other, 1_000);            // Other petted it long ago
        Tick();
        Tick(30);
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);   // it eats a new bait
        Tick();
        Assert.True(NativeTaming.PetStep(Dog).Ok);               // a step nobody is named for
        Assert.Null(Step(1).By);
    }

    [Fact]
    public void An_animal_first_seen_while_it_eats_does_not_take_its_old_acceptance_for_a_petting()
    {
        var fox = new EntityId(3001);
        _w.AddDog(fox);
        Accepted(Other, 1_000, fox);
        _w.Set(fox, NativeTamingRuntime.StateEat, bait: 77);
        for (var i = 0; i < 10; i++) Tick();   // the watch lists the wild animals again every 50 steps
        _w.Set(fox, NativeTamingRuntime.StateEat, bait: 0, progress: 1);
        _events.Clear();
        Tick();
        Assert.Null(Assert.Single(_events.OfType<NativeTamingProgressEvent>()).By);
    }

    // A hook is a mod's code: it runs as that mod (ModContext.CurrentMod, its scheduler), as every handler Kiln calls does
    // (ModInvoke). It ran as no mod: what it did was nobody's (a spawn, a pet record, a subscription never went with the
    // mod's unload), and its exceptions went to Kiln's log instead of the mod's.
    [Fact]
    public void A_hook_runs_as_the_mod_that_hooked()
    {
        var mod = HostAccess.CreateContext(new ModInfo("my-mod", "My mod", "1.0.0", "."), 31, ".");
        ModContext? during = null;
        var was = ModContext.CurrentMod;
        IDisposable h;
        ModContext.CurrentMod = mod;
        try { h = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook { Progress = _ => during = ModContext.CurrentMod }); }
        finally { ModContext.CurrentMod = was; }
        using (h) Step(1);
        Assert.Same(mod, during);
        Assert.Same(was, ModContext.CurrentMod);
    }

    // A hook that answers Remove when kiln.spawn cannot remove the body (spawn.destroy off): the watch threw out of its
    // look after the tame was posted and before it noted it, so every look after posted the tame again (a mod making a pet
    // of each NativeTamedEvent made one every 5 steps). The tame is posted once, and the failure is logged.
    [Fact]
    public void A_tame_whose_removal_fails_is_posted_once()
    {
        _w.DestroyThrows = new KilnUnavailableException("spawn.destroy", "off on this build");
        using var h = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        _w.Parts[(Dog, "IsTame")] = [1];
        Tick();
        Tick();
        Tick();
        Assert.Single(_events.OfType<NativeTamedEvent>());
        Assert.Contains(_logged, l => l.Contains("did not remove") && l.Contains("spawn.destroy"));
    }

    // kiln.creatures could not name the animal when the watch first saw it (not ready yet): its id is read again, or a
    // mod's hook on it never applies.
    [Fact]
    public void A_creature_id_unknown_at_first_sight_is_read_again()
    {
        var fox = new EntityId(3002);
        _w.AddDog(fox);
        var seen = new List<NativeTamingProgressEvent>();
        using var h = NativeTaming.Hook("my-mod:fox", new NativeTamingHook { Progress = seen.Add });
        for (var i = 0; i < 10; i++) Tick();
        _w.Ids[fox] = "my-mod:fox";
        _w.Set(fox, NativeTamingRuntime.StateEat, bait: 0, progress: 1);
        Tick();
        Assert.Equal("my-mod:fox", Assert.Single(seen).CreatureId);
    }

    // owner 11-27: PetStep for a player is a normal API (no KILNX002): its server side is lab-proven, and a mod uses it to
    // name who made a step. PetStep(creature), the one with nobody named, stays experimental until a real client shows it.
    [Fact]
    public void PetStep_for_a_player_is_not_experimental_and_PetStep_alone_still_is()
    {
        static bool Experimental(params Type[] args) => typeof(NativeTaming).GetMethod(nameof(NativeTaming.PetStep), args)!
            .GetCustomAttributes(typeof(System.Diagnostics.CodeAnalysis.ExperimentalAttribute), false).Length > 0;
        Assert.False(Experimental(typeof(EntityId), typeof(PlayerRef)));
        Assert.True(Experimental(typeof(EntityId)));
    }

    // Two mods' hooks may overlap (one on game:animal_wildlife_*, another on game:animal_wildlife_dog_*): the most
    // specific applies, so the first mod no longer gets dogs, which it was never told. Kiln says so in the log when the
    // second hook is set, naming both mods and both ids; a mod overlapping its own hooks is no news.
    [Fact]
    public void A_hook_that_overlaps_another_mod_s_hook_says_so()
    {
        var a = HostAccess.CreateContext(new ModInfo("mod-a", "A", "1.0.0", "."), 41, ".");
        var b = HostAccess.CreateContext(new ModInfo("mod-b", "B", "1.0.0", "."), 42, ".");
        var was = ModContext.CurrentMod;
        try
        {
            ModContext.CurrentMod = a;
            using var wide = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook());
            using var own = NativeTaming.Hook("game:animal_wildlife_cat_*", new NativeTamingHook());
            Assert.Empty(_logged);
            ModContext.CurrentMod = b;
            using var narrow = NativeTaming.Hook("game:animal_wildlife_dog_*", new NativeTamingHook());
            Assert.Contains(_logged, l => l.Contains("mod-b") && l.Contains("mod-a") && l.Contains("game:animal_wildlife_dog_*") && l.Contains("game:animal_wildlife_*"));
            _logged.Clear();
            using var exact = NativeTaming.Hook("game:animal_wildlife_cat_01", new NativeTamingHook());
            Assert.Contains(_logged, l => l.Contains("game:animal_wildlife_cat_01") && l.Contains("game:animal_wildlife_cat_*"));
        }
        finally { ModContext.CurrentMod = was; }
    }

    // A late call (code of a mod that already unloaded: its thread, a timer, an await) hooked the id with the gone mod's
    // hook: its code stayed referenced, its taming went to it, and the next load of the mod was refused ("hooked already").
    // R6 (DECISIONS "Late calls R6", rule (b); For R6 B20, C21): code Kiln runs for a mod as it unloads (the retired
    // instance on the thread) gets Hook's 0.2.0-dev.33.23 checks and their throws (an id that is none, an id another load
    // hooks already), then hooks nothing, logged once: 33.23 hooked it for good. Code of the gone mod with no mod on the
    // thread makes no check and hooks nothing.
    [Fact]
    public void The_retired_instances_hook_gets_33_23s_checks_and_then_hooks_nothing()
    {
        var old = new ModContext(new ModInfo("retired-hook", "retired-hook", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 0x7d03 };
        var next = new ModContext(new ModInfo("retired-hook", "retired-hook", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 0x7d04 };
        var was = ModContext.CurrentMod;
        ModContext.CurrentMod = next;
        try { _ = NativeTaming.Hook("retired-hook:fox", new NativeTamingHook { Progress = _ => { } }); }
        finally { ModContext.CurrentMod = was; }
        var held = NativeTamingRuntime.HookOf("retired-hook:fox");
        var thrown = new List<string>();
        void Try(Action hook)
        {
            try { hook(); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { lock (thrown) thrown.Add(e.GetType().Name); }
        }
        Kiln.TestKit.LateCalls.LateCall(old, () =>
        {
            Try(() => NativeTaming.Hook("Retired-Hook:Fox", new NativeTamingHook { Progress = _ => { } }));
            Try(() => NativeTaming.Hook("retired-hook:fox", new NativeTamingHook { Progress = _ => { } }));
            Try(() => NativeTaming.Hook("retired-hook:wolf", new NativeTamingHook { Progress = _ => { } }).Dispose());
        }, () => (NativeTamingRuntime.HookOf("retired-hook:fox") == held, NativeTamingRuntime.HookOf("retired-hook:wolf") is null));
        // the retired instance, on the tick and on a worker: a bad id, then the next load's id
        Assert.Equal(["ArgumentException", "InvalidOperationException", "ArgumentException", "InvalidOperationException"], thrown);
        Assert.Null(NativeTamingRuntime.HookOf("retired-hook:wolf"));
        next.Retire();
        Assert.Null(NativeTamingRuntime.HookOf("retired-hook:fox"));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_hooks_nothing_and_leaves_the_id_to_the_next_load()
    {
        var old = new ModContext(new ModInfo("late-hook", "late-hook", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 0x7d01 };
        Kiln.TestKit.LateCalls.LateCall(old, () => NativeTaming.Hook("late-hook:fox", new NativeTamingHook { Progress = _ => { } }).Dispose(),
            () => NativeTamingRuntime.HookOf("late-hook:fox") is null, refused: static _ => false);
        Kiln.TestKit.LateCalls.LateCall(old, () => _ = NativeTaming.Hook("late-hook:fox", new NativeTamingHook { Progress = _ => { } }),
            () => NativeTamingRuntime.HookOf("late-hook:fox") is null, refused: static _ => false);
        Assert.Null(NativeTamingRuntime.HookOf("late-hook:fox"));
        var next = new ModContext(new ModInfo("late-hook", "late-hook", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 0x7d02 };
        var was = ModContext.CurrentMod;
        ModContext.CurrentMod = next;
        try { _ = NativeTaming.Hook("late-hook:fox", new NativeTamingHook { Progress = _ => { } }); }
        finally { ModContext.CurrentMod = was; }
        Assert.NotNull(NativeTamingRuntime.HookOf("late-hook:fox"));
        next.Retire();
        Assert.Null(NativeTamingRuntime.HookOf("late-hook:fox"));
    }
}
