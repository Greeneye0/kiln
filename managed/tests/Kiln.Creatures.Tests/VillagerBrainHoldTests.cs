// SPDX-License-Identifier: MIT
// Since 1.0: a mod's own brain drives a villager without a combat body while his villager worker rests (VillagerHolds.Brain.cs).
// Everything else that wants him goes before it, in whatever order they come and go, and the brain has him again afterwards.
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class VillagerBrainHoldTests : IDisposable
{
    // StartBrain is the tick thread's. The backend an earlier test left (KilnHarness's has a thread of its own) must not decide that.
    private sealed class OnTheTickThread : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private readonly IKilnBackend _was = Backend.Current;
    public VillagerBrainHoldTests() => Backend.Current = new OnTheTickThread();
    public void Dispose() => Backend.Current = _was;

    private const uint All = VillagerHolds.SkipWorker | VillagerHolds.GetUp | VillagerHolds.NoRoam | VillagerHolds.KeepHome |
                             VillagerHolds.Passive | VillagerHolds.RestWorker;
    private const uint Rest = VillagerHolds.RestWorker | VillagerHolds.GetUp | VillagerHolds.NoRoam | VillagerHolds.KeepHome;
    private static readonly EntityId E = new(42);
    private const uint Npc = 0x672da6c9;
    private static readonly Villager V = new(E, Npc);
    private static readonly WorldPosition Home = new(100, 10, 100);

    /// <summary>kiln.routines as these holds meet it: one hold per villager with the flags of the last call; his worker rests when that
    /// hold rests it and nothing wakes it.</summary>
    private sealed class Rig
    {
        public uint Takes = All;
        public uint? Native;          // the native hold's flags; null: none
        public bool Awake, Routine, Talks;   // something wakes his worker now; a routine decides for him; a player talks to him
        public long Now = 1000, Session = 1;
        public WorldPosition? At = Home;
        public VillagerState State = VillagerState.Idle;
        public double Leash = 51;
        public readonly List<string> Log = [];
        public readonly VillagerHolds H;
        public ModContext? Mod;

        public Rig()
        {
            H = new VillagerHolds
            {
                NativeHold = n => Take(n, 0), NativeHoldWith = Take,
                NativeRelease = _ => { Native = null; Log.Add("release"); },
                NativeFlags = () => Takes, Available = () => true, CurrentMod = () => Mod,
                NativeRests = n => n == Npc && Native is { } f && (f & (VillagerHolds.RestWorker | VillagerHolds.SkipWorker)) == VillagerHolds.RestWorker && !Awake && !Routine,
                RoutineDecides = _ => Routine, TalksNow = _ => Talks, WhyOff = row => $"{row} is off",
                Session = () => Session, Clock = () => Now, PositionOf = _ => At, StateOf = _ => State, HomeOf = _ => Home,
                LeashOf = _ => Leash, TeleportsOf = _ => 0, Walking = _ => false, MoveTo = (_, _) => null, Post = _ => { }, Warn = Log.Add,
                Widen = (_, r) => { Log.Add($"spot {r}"); Leash = r + 1; return true; }, Narrow = _ => { Log.Add("spot narrow"); return true; },
                WidenBrain = (_, r) => { Log.Add($"brain {r}"); Leash = r + 1; return true; }, NarrowBrain = _ => { Log.Add("brain narrow"); Leash = 51; return true; },
                NarrowAll = () => Log.Add("narrow all"),
            };
            H.SendGoTo = (n, at) => { H.Sent(n); Log.Add($"goto {at.X}"); };
        }

        private bool Take(uint npc, uint flags)
        {
            var alone = (flags & VillagerHolds.Passive) == 0 || flags == (VillagerHolds.Passive | VillagerHolds.KeepHome);
            if ((flags & ~Takes) != 0 || !alone) return false;
            Native = flags;
            return true;
        }

        public void Pump(long ms = VillagerHolds.PumpMs)
        {
            Now += ms;
            H.Pump();
        }
    }

    [Fact]
    public void A_brain_has_him_while_his_worker_rests_and_only_then()
    {
        var r = new Rig();
        Assert.False(r.H.BrainHas(E));
        Assert.Null(r.H.StartBrain(V, null));
        Assert.Equal(Rest, r.Native);
        Assert.True(r.H.BrainHas(E));
        r.Awake = true;  // a player talks to him, a player's summon, water
        Assert.False(r.H.BrainHas(E));
        r.Awake = false;
        Assert.True(r.H.BrainHas(E));
        Assert.False(r.H.IsHeld(E));  // Villager.IsHeld is HoldAt's and Follow's
        Assert.False(r.H.SkipsWorker(E));
        r.H.EndBrain(V);
        Assert.False(r.H.BrainHas(E));
        Assert.Null(r.Native);
        Assert.Equal(0, r.H.Count);
    }

    public static TheoryData<int, uint> Others => new()
    {
        { VillagerHolds.ForFollow, VillagerHolds.GetUp | VillagerHolds.NoRoam | VillagerHolds.KeepHome },
        { VillagerHolds.ForSpot, VillagerHolds.KeepHome },
        { VillagerHolds.ForStay, VillagerHolds.KeepHome | VillagerHolds.Passive },
        { VillagerHolds.ForWalk, VillagerHolds.NoRoam | VillagerHolds.KeepHome },
        { VillagerHolds.ForFight, VillagerHolds.SkipWorker },
    };

    [Theory, MemberData(nameof(Others))]
    public void Every_other_hold_goes_before_the_brain_in_either_order(int other, uint flags)
    {
        // the brain first
        var r = new Rig();
        Assert.Null(r.H.StartBrain(V, null));
        r.H.Retain(E, Npc, other);
        Assert.Equal(flags, r.Native);  // exactly what it has without a brain: never resting
        Assert.False(r.H.BrainHas(E));
        r.H.Drop(E, other);
        Assert.Equal(Rest, r.Native);
        Assert.True(r.H.BrainHas(E));
        // and the brain goes while the other stays
        r.H.Retain(E, Npc, other);
        r.H.EndBrain(V);
        Assert.Equal(flags, r.Native);
        r.H.Drop(E, other);
        Assert.Null(r.Native);

        // the other first
        var q = new Rig();
        q.H.Retain(E, Npc, other);
        Assert.Null(q.H.StartBrain(V, null));
        Assert.Equal(flags, q.Native);
        Assert.False(q.H.BrainHas(E));
        q.H.Drop(E, other);
        Assert.Equal(Rest, q.Native);
        Assert.True(q.H.BrainHas(E));
        q.H.EndBrain(V);
        Assert.Null(q.Native);
    }

    [Fact]
    public void A_stay_without_a_native_hold_of_its_own_gives_him_back_to_the_brain()
    {
        var r = new Rig { Takes = All & ~(VillagerHolds.KeepHome | VillagerHolds.Passive) };  // routines.keep_home is off
        Assert.Null(r.H.StartBrain(V, null));
        r.H.Retain(E, Npc, VillagerHolds.ForStay);
        Assert.Null(r.Native);  // a Stay holds nothing here
        Assert.False(r.H.BrainHas(E));
        r.H.Drop(E, VillagerHolds.ForStay);
        r.Pump();
        Assert.Equal(VillagerHolds.RestWorker | VillagerHolds.GetUp | VillagerHolds.NoRoam, r.Native);
        Assert.True(r.H.BrainHas(E));
    }

    [Fact]
    public void A_brain_is_refused_with_the_reason_where_his_worker_cannot_rest()
    {
        var r = new Rig { Takes = All & ~VillagerHolds.RestWorker };
        Assert.Contains("routines.rest_worker is off", r.H.StartBrain(V, null));
        Assert.Equal(0, r.H.Count);
        r.H.Available = () => false;
        Assert.Contains("villagers.hold is off", r.H.StartBrain(V, null));
        r.H.Available = () => true;
        r.Takes = All;
        r.H.NativeHoldWith = (_, _) => false;  // every villager's hold is taken, or no server world runs
        Assert.NotNull(r.H.StartBrain(V, null));
        Assert.Equal(0, r.H.Count);
        // the feature goes while he is held (a hook failed): no plain hold is left to stand him still
        var q = new Rig();
        q.H.StartBrain(V, null);
        q.Takes = All & ~VillagerHolds.RestWorker;
        q.H.Retain(E, Npc, VillagerHolds.ForSpot);
        q.H.Drop(E, VillagerHolds.ForSpot);
        Assert.Null(q.Native);
        Assert.False(q.H.BrainHas(E));
    }

    [Fact]
    public void A_command_on_its_way_holds_the_brain_back_until_his_worker_had_time_to_wake()
    {
        var r = new Rig();
        r.H.StartBrain(V, null);
        Assert.True(r.H.BrainHas(E));
        r.H.Sent(Npc);  // Villager.GoTo, Teleport: at once, in the same step, though his worker still rests
        Assert.False(r.H.BrainHas(E));
        r.Now += VillagerHolds.CommandMs - 1;
        Assert.False(r.H.BrainHas(E));
        r.Now++;
        Assert.True(r.H.BrainHas(E));
        r.H.Sent(Npc + 1);  // somebody else's
        Assert.True(r.H.BrainHas(E));
    }

    // What Kiln.Blocks asks in the step a brain lost him (VillagerMinds.Civilian.cs): one that ended for nobody waits longer each time.
    [Fact]
    public void Who_wanted_him_is_found_when_there_is_somebody()
    {
        var r = new Rig();
        Assert.False(r.H.Wanted(E));  // not held at all
        r.H.StartBrain(V, null);
        Assert.False(r.H.Wanted(E));
        r.Awake = true;               // his worker does not rest, and nothing says why
        Assert.False(r.H.Wanted(E));
        r.Talks = true;
        Assert.True(r.H.Wanted(E));
        r.Talks = false;
        r.Routine = true;
        Assert.True(r.H.Wanted(E));
        r.Routine = false;
        r.H.Sent(Npc);
        Assert.True(r.H.Wanted(E));
        r.Now += VillagerHolds.CommandMs;
        Assert.False(r.H.Wanted(E));
        foreach (var other in new[] { VillagerHolds.ForFollow, VillagerHolds.ForSpot, VillagerHolds.ForStay, VillagerHolds.ForWalk, VillagerHolds.ForFight })
        {
            r.H.Retain(E, Npc, other);
            Assert.True(r.H.Wanted(E));
            r.H.Drop(E, other);
            Assert.False(r.H.Wanted(E));
        }
        foreach (var state in Enum.GetValues<VillagerState>())
        {
            r.State = state;
            var command = state is VillagerState.Roam or VillagerState.Start or VillagerState.FindBed;
            Assert.Equal(command, r.H.TookCommand(E));
            Assert.Equal(command || state == VillagerState.NpcSocializing, r.H.Wanted(E));
        }
        r.Session = 2;                // of another world: nobody's
        Assert.False(r.H.Wanted(E));
    }

    [Theory]
    [InlineData(VillagerState.Sitting, true)]
    [InlineData(VillagerState.Interacting, true)]
    [InlineData(VillagerState.NpcSocializing, true)]
    [InlineData(VillagerState.Eating, true)]
    [InlineData(VillagerState.FindTarget, true)]
    [InlineData(VillagerState.GoToTarget, true)]
    [InlineData(VillagerState.FindBed, true)]
    [InlineData(VillagerState.Sleep, false)]                 // kiln.routines gets him up beside his bed (GET_UP)
    [InlineData(VillagerState.Start, false)]                 // no player near: no command is taken there
    [InlineData(VillagerState.Roam, false)]                  // a GoTo somebody sent him
    [InlineData(VillagerState.WaitingCloseToPlayer, false)]  // a player has him
    [InlineData(VillagerState.AvoidBuildingCursor, false)]
    [InlineData(VillagerState.InsideWater, false)]
    public void What_he_was_at_is_ended_for_the_brain(VillagerState state, bool sent)
    {
        var r = new Rig { State = state, Awake = true };
        r.H.StartBrain(V, null);
        r.Pump();
        Assert.Equal(sent ? ["goto 100"] : [], r.Log);
        for (var i = 0; i < 3; i++) r.Pump();
        Assert.Equal(sent ? 1 : 0, r.Log.Count);  // one in four seconds
        r.Pump();
        Assert.Equal(sent ? 2 : 0, r.Log.Count);
        r.State = VillagerState.Idle;
        r.Pump(60_000);
        Assert.Equal(sent ? 2 : 0, r.Log.Count);
    }

    [Fact]
    public void Nobody_gets_him_up_from_what_another_wants_of_him()
    {
        var r = new Rig { State = VillagerState.Interacting, Awake = true, Routine = true };
        r.H.StartBrain(V, null);
        for (var i = 0; i < 10; i++) r.Pump();  // his routine's work: a GoTo would suspend it
        Assert.Empty(r.Log);
        r.Routine = false;
        r.H.Retain(E, Npc, VillagerHolds.ForStay);  // a Stay lets him live where he stays
        for (var i = 0; i < 10; i++) r.Pump();
        Assert.Empty(r.Log);
        r.H.Drop(E, VillagerHolds.ForStay);
        r.Pump();
        Assert.Equal(["goto 100"], r.Log);
    }

    [Fact]
    public void The_games_leash_reaches_to_where_the_brain_takes_him_and_no_further_than_the_hold()
    {
        var r = new Rig();
        r.H.StartBrain(V, null);
        r.Pump();
        Assert.Null(r.H.BrainWidened(E));
        r.At = new WorldPosition(140, 10, 100);  // 40 m of the game's 51: a talk there would still leave him, the next steps not
        r.Pump();
        Assert.Equal(256, r.H.BrainWidened(E));
        r.Pump();
        Assert.Single(r.Log);  // once
        r.At = new WorldPosition(360, 10, 100);
        r.Pump();
        Assert.Equal(512, r.H.BrainWidened(E));
        // a HoldAt keeps its own layer, and its end leaves the brain's
        r.H.Retain(E, Npc, VillagerHolds.ForSpot);
        r.H.Drop(E, VillagerHolds.ForSpot);
        Assert.Equal(["brain 256", "brain 512"], r.Log);
        r.H.EndBrain(V);
        Assert.Equal("release", r.Log[^1]);
        Assert.Contains("brain narrow", r.Log);
        // refused: said once, and he is still the brain's
        var q = new Rig { At = new WorldPosition(300, 10, 100) };
        q.H.WidenBrain = (_, _) => false;
        q.H.StartBrain(V, null);
        for (var i = 0; i < 5; i++) q.Pump();
        Assert.Contains("its brain took it 200 m from its home", Assert.Single(q.Log));
        Assert.True(q.H.BrainHas(E));
    }

    [Fact]
    public void It_ends_with_the_villager_the_mod_and_the_world()
    {
        var gone = new Rig();
        gone.H.StartBrain(V, null);
        gone.At = null;  // despawned
        gone.Pump();
        Assert.Null(gone.Native);
        Assert.Equal(0, gone.H.Count);

        var mod = new ModContext(new ModInfo("a", "a", "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = 73 };
        var unloaded = new Rig();
        unloaded.H.StartBrain(V, mod);
        unloaded.H.Retain(E, Npc, VillagerHolds.ForFollow);  // another mod's
        mod.Retire();
        Assert.False(unloaded.H.BrainHas(E));
        Assert.Equal(VillagerHolds.GetUp | VillagerHolds.NoRoam | VillagerHolds.KeepHome, unloaded.Native);  // the Follow goes on
        unloaded.H.Drop(E, VillagerHolds.ForFollow);
        Assert.Null(unloaded.Native);

        var world = new Rig { At = new WorldPosition(300, 10, 100) };
        world.H.StartBrain(V, null);
        world.Pump();
        world.H.Clear();  // the world stops: kiln.routines forgot its holds itself
        Assert.False(world.H.BrainHas(E));
        Assert.Equal("narrow all", world.Log[^1]);
        Assert.DoesNotContain("release", world.Log);

        // another world, and the entity id names another villager there: nothing is his
        var reused = new Rig();
        reused.H.StartBrain(V, null);
        reused.Session = 2;
        Assert.False(reused.H.BrainHas(E));
        reused.Pump();
        Assert.Equal(0, reused.H.Count);
    }
}
