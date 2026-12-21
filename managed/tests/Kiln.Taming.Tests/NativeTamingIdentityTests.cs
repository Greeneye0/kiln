// SPDX-License-Identifier: MIT
// 1.0: the native taming watch tells animals apart by their entity serial, not by their id alone. The game reuses an entity
// id once its entity is gone, and the watch keeps what it saw of an id (progress, bait, petter, who made the steps, the
// tame) from one look to the next (every 5 steps; the wild animals are listed again every 50) and through a time nobody
// listens. Before 1.0 an animal that took a gone animal's id inside that window, or during such a gap, was read against the
// gone animal: a false or late step, bait or tame (and a hook's Remove took the new animal away), and Read named the gone
// animal's petter. The serial is kiln.world's incarnation of the id (world.entity_incarnation, the identity PlaceBait checks
// too): another one under the same id is another animal, seen fresh. The same serial is the same animal, as before 1.0
// (TamedBy kept through a gap). A serial Kiln cannot read checks nothing: the watch reads as before 1.0.
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]   // Backend.Current and the runtimes' seams are process-wide
public sealed class NativeTamingIdentityTests : IDisposable
{
    private static readonly EntityId Dog = new(2042);
    private static readonly EntityId Bot = new(16);
    private static readonly PlayerRef BotRef = new(76561198000000016, Guid.Parse("00000000-0000-0000-0000-000000000016"), new EntityRef(Bot, 1));
    private const string DogId = "game:animal_wildlife_dog_05_white_ag2";
    private const string GoatId = "game:animal_wildlife_goat_01";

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
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private bool _listening = true;
    private ulong _step;

    public NativeTamingIdentityTests()
    {
        Kiln.Backend.Current = new Backend();
        NativeTamingRuntime.Reset();
        NativeTamingTests.InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Available = () => true;
        NativeTamingRuntime.Observing = () => true;
        NativeTamingRuntime.Sink = _events.Add;
        NativeTamingRuntime.Listening = () => _listening;
        NativeTamingRuntime.Log = _ => { };
        _w.AddDog(Dog);
        _w.Ids[Dog] = DogId;
        _w.Generations[Dog] = 1;       // the dog's serial (kiln.world's incarnation of 2042)
        _w.InGame.Add((Bot, BotRef));
        Tick();                         // the watch sees the dog for the first time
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

    // the dog makes a step named for the bot (a mod's PetStep for the bot)
    private void StepByBot(byte progress)
    {
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 77);
        Tick();
        NativeTamingRuntime.Petted(Dog, BotRef);
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 0, progress: progress);
        Tick();
    }

    // the dog is gone and another animal has its id: a goat with another serial, in the state given
    private void GoatTakesTheId(uint serial, byte state = 0, byte progress = 0, bool tame = false, uint bait = 0)
    {
        _w.Parts.Remove((Dog, "IsTame"));
        _w.AddDog(Dog);
        _w.Ids[Dog] = GoatId;
        _w.Generations[Dog] = serial;
        _w.Set(Dog, state, bait: bait, progress: progress);
        if (tame) _w.Parts[(Dog, "IsTame")] = [1];
    }

    // ---- an id the game reuses inside the watch's window ----

    [Fact]
    public void A_tamed_animal_that_takes_a_gone_animal_s_id_between_two_looks_is_a_new_animal_no_tame_no_Remove()
    {
        using var h = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        StepByBot(1);
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.LastStepBy);
        _events.Clear();

        GoatTakesTheId(serial: 2, progress: 2, tame: true);    // a player's farm goat, its steps done long ago
        var read = NativeTaming.Read(Dog)!;                    // before the watch's next look
        Assert.Equal(((PlayerRef?)null, (PlayerRef?)null, GoatId), (read.LastStepBy, read.TamedBy, read.CreatureId));
        for (var i = 0; i < 12; i++) Tick();                   // through a new list of the wild animals too
        Assert.Empty(_events);
        Assert.Empty(_w.Destroyed);
        Assert.Null(NativeTaming.Read(Dog)!.TamedBy);

        _w.Set(Dog, 0, progress: 1);                           // the goat's own change is watched as before
        Tick();
        var ev = Assert.IsType<NativeTamingProgressEvent>(Assert.Single(_events));
        Assert.Equal((2, 1, NativeTamingCause.Other, GoatId), (ev.Before, ev.After, ev.Cause, ev.CreatureId));
    }

    [Fact]
    public void A_wild_animal_that_takes_the_id_carries_no_progress_no_bait_and_no_petter_of_the_gone_one()
    {
        _w.AddDog(Dog, steps: 3);
        Tick();
        StepByBot(1);
        _w.Alive.Add(new EntityId(9001));
        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 9001, progress: 1);   // eating a bait
        Tick();
        NativeTamingRuntime.Petted(Dog, BotRef);                               // and a PetStep for the bot, no step from it yet
        _events.Clear();

        _w.Alive.Remove(new EntityId(9001));
        GoatTakesTheId(serial: 2, state: NativeTamingRuntime.StateEat, bait: 9002);   // a wild goat at 0, eating its own bait
        _w.Alive.Add(new EntityId(9002));
        Tick();
        Assert.Empty(_events);                                 // no startle (1 -> 0) and no eaten bait 9001

        _w.Set(Dog, NativeTamingRuntime.StateEat, bait: 9002, progress: 1);   // the goat's own step, nobody petting it
        Tick();
        var ev = Assert.IsType<NativeTamingProgressEvent>(Assert.Single(_events));
        Assert.Equal((0, 1, NativeTamingCause.Step, (PlayerRef?)null, GoatId), (ev.Before, ev.After, ev.Cause, ev.By, ev.CreatureId));
        Assert.Null(NativeTaming.Read(Dog)!.LastStepBy);
    }

    // ---- a time nobody listens ----

    [Fact]
    public void Through_a_listening_gap_the_same_animal_keeps_its_TamedBy_and_its_late_changes_as_before()
    {
        _w.AddDog(Dog, steps: 1);
        Tick();
        StepByBot(1);
        _w.Parts[(Dog, "IsTame")] = [1];
        Tick();
        Assert.Equal(BotRef, Assert.Single(_events.OfType<NativeTamedEvent>()).TamedBy);
        _events.Clear();

        _listening = false;                                    // every listener and hook gone (a mod reloads)
        for (var i = 0; i < 30; i++) Tick();
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.TamedBy);
        _w.Set(Dog, 0, progress: 0);                           // the same animal changes while nobody listens
        _listening = true;
        Tick();
        var ev = Assert.IsType<NativeTamingProgressEvent>(Assert.Single(_events));   // seen late, as before 1.0
        Assert.Equal((1, 0, NativeTamingCause.Other), (ev.Before, ev.After, ev.Cause));
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.TamedBy);
        Assert.Empty(_events.OfType<NativeTamedEvent>());
    }

    [Fact]
    public void After_a_listening_gap_a_new_animal_on_the_id_is_seen_fresh_no_false_tame_and_no_old_petter()
    {
        using var h = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        StepByBot(1);
        _events.Clear();

        _listening = false;
        for (var i = 0; i < 30; i++) Tick();
        GoatTakesTheId(serial: 7, progress: 2, tame: true);    // meanwhile the dog went and a farm goat has 2042
        var read = NativeTaming.Read(Dog)!;
        Assert.Equal(((PlayerRef?)null, (PlayerRef?)null), (read.LastStepBy, read.TamedBy));
        _listening = true;
        for (var i = 0; i < 12; i++) Tick();
        Assert.Empty(_events);
        Assert.Empty(_w.Destroyed);
        Assert.Null(NativeTaming.Read(Dog)!.TamedBy);
    }

    // ---- a serial Kiln cannot read ----

    [Fact]
    public void A_serial_Kiln_cannot_read_checks_nothing_the_watch_reads_as_before_and_drops_no_event()
    {
        using var h = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        _w.FailLookup = true;                                  // kiln.world's identity read is off, or busy, from here on
        StepByBot(1);
        Assert.Equal(BotRef, Assert.Single(_events.OfType<NativeTamingProgressEvent>()).By);
        _events.Clear();
        GoatTakesTheId(serial: 2, progress: 1, tame: true);    // unseen without the serial: read as the dog, as before 1.0
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.LastStepBy);
        Tick();
        Assert.Equal(BotRef, Assert.Single(_events.OfType<NativeTamedEvent>()).TamedBy);
        Assert.Equal([Dog], _w.Destroyed);
    }

    // An id without an incarnation (an entity born before kiln.world's ledger started, or one it forgot) reads serial 0: the
    // watch reads it as before 1.0. A serial it reads later is the same animal's from then on (no reset); a serial that turns
    // unreadable drops no event; and the serial it kept still tells the next animal on the id apart.
    [Fact]
    public void An_id_without_a_serial_reads_as_before_and_the_first_serial_read_later_is_kept()
    {
        var fox = new EntityId(3000);
        using var h = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        _w.AddDog(fox, steps: 3);
        _w.Ids[fox] = DogId;
        _w.Generations[fox] = 0;
        for (var i = 0; i < 10; i++) Tick();                  // listed again: the watch sees it
        _events.Clear();
        _w.Set(fox, 0, progress: 1);
        Tick();
        Assert.Single(_events.OfType<NativeTamingProgressEvent>());
        _w.Generations[fox] = 5;                               // its serial can be read now: the same animal
        _w.Set(fox, 0, progress: 2);
        Tick();
        Assert.Equal(2, _events.OfType<NativeTamingProgressEvent>().Count());
        _w.FailLookup = true;                                  // known, then unreadable: no event dropped
        _w.Set(fox, 0, progress: 0);
        Tick();
        Assert.Equal(3, _events.OfType<NativeTamingProgressEvent>().Count());

        _w.FailLookup = false;                                 // a farm goat takes 3000: serial 6, not the kept 5
        _w.Ids[fox] = GoatId;
        _w.Generations[fox] = 6;
        _w.Set(fox, 0, progress: 2);
        _w.Parts[(fox, "IsTame")] = [1];
        _events.Clear();
        Tick();
        Assert.Empty(_events);
        Assert.Empty(_w.Destroyed);
    }

    // ---- world load ----

    // The dedicated server steps its world while its save loads (docs/re/spawn.md, world load states), so the watch can look
    // before the loader makes an entity again under an id it already saw. The loader's entity is a new serial: a new animal.
    [Fact]
    public void An_animal_the_save_makes_again_under_an_id_the_watch_saw_is_a_new_animal_no_false_tame_while_it_loads()
    {
        using var h = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        _events.Clear();
        GoatTakesTheId(serial: 40, progress: 2, tame: true);   // the save's farm goat, made again under 2042 by the loader
        for (var i = 0; i < 12; i++) Tick();
        Assert.Empty(_events);
        Assert.Empty(_w.Destroyed);
    }

    // A load is a new world session (a dedicated server's start, a hosted world's start), and kiln.world's serials are of one
    // process's ledger: every animal has a new one there. The watch is one session's anyway (1.0, F3), so the serial changes
    // nothing at a load: no event, nothing removed, and TamedBy reads null as in 33.22 (the game keeps no tamer).
    [Fact]
    public void A_world_load_gives_every_animal_a_new_serial_and_changes_nothing_the_watch_is_one_session_s()
    {
        ulong session = 1;
        NativeBaitRuntime.Epoch = () => session;
        using var h = NativeTaming.Hook("game:animal_wildlife_*", new NativeTamingHook { Tamed = _ => NativeTamedOutcome.Remove });
        _w.AddDog(Dog, steps: 1);
        _w.Generations[Dog] = 1;
        Tick();
        StepByBot(1);
        _w.Parts[(Dog, "IsTame")] = [1];
        Tick();
        Assert.Equal(BotRef, NativeTaming.Read(Dog)!.TamedBy);
        Assert.Equal([Dog], _w.Destroyed);                     // the hook's Remove in session 1
        _w.Destroyed.Clear();
        _w.Alive.Add(Dog);
        _events.Clear();

        session = 2;                                           // the world loads again: the same farm dog, a new serial
        _w.Generations[Dog] = 900;
        Assert.Null(NativeTaming.Read(Dog)!.TamedBy);
        for (var i = 0; i < 12; i++) Tick();
        Assert.Empty(_events);
        Assert.Empty(_w.Destroyed);
        Assert.Null(NativeTaming.Read(Dog)!.TamedBy);
    }

    // ---- the cost of a look ----

    // The watch reads the serial of every listed animal at every look. Where the game world cannot read it (the row
    // world.entity_incarnation off: a game build sigdb has not qualified yet, or a stopped ledger) it answers none without
    // an exception each: a throw per animal per look would allocate and unwind hundreds of times every 5 steps.
    [Fact]
    public void Where_the_game_world_cannot_read_a_serial_it_answers_none_without_an_exception()
    {
        NativeTamingRuntime.World = new GameNativeTamingWorld();
        Assert.False(Capabilities.Is("world.entity_incarnation"));
        var me = Environment.CurrentManagedThreadId;
        var thrown = 0;
        void Count(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (Environment.CurrentManagedThreadId == me) thrown++;
        }
        var serials = new List<BaitIdentity>();
        AppDomain.CurrentDomain.FirstChanceException += Count;
        try
        {
            for (var i = 0u; i < 100; i++) serials.Add(NativeTamingRuntime.SerialOf(new EntityId(3000 + i)));
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Count; }
        Assert.All(serials, s => Assert.Equal(default, s));
        Assert.Equal(0, thrown);
    }
}
