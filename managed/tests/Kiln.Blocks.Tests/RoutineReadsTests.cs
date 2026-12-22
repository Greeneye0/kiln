// SPDX-License-Identifier: MIT
// Routines' reads (since 1.0; API contract section 5, every do has a get): PlaceOf and Places read back SetPlace and
// ClearPlace, Station and Stations read back DefineStation and RemoveStation. Through the public calls, on a table this
// test serves in place of kiln.routines (the framework and travel members); the driver's entity capture and positions are
// faked, nothing else.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.BlockTests;

public sealed unsafe class RoutineReadsTests : IDisposable
{
    private const string ModId = "routine-reads", OtherId = "routine-reads-other";

    // ---- the table this test serves ------------------------------------------------------------------------------

    private sealed class Backend_ : IKilnBackend
    {
        public bool Tick = true, Table = true;
        public string Version => "test";
        public bool IsTickThread => Tick;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => Table && name == RoutineNative.Service ? (nint)Served : 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private static readonly RoutineNative.Table* Served = MakeTable();
    private static readonly List<(ulong Owner, uint Npc, string Name, bool Point)> SetPlaces = [];
    private static readonly List<ulong> Claims = [];

    private static RoutineNative.Table* MakeTable()
    {
        var t = (RoutineNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(RoutineNative.Table));  // process lifetime
        t->Header = new ServiceHeader { Size = (uint)sizeof(RoutineNative.Table), Version = 1 };
        t->RevokeOwner = &RevokeOwner;
        t->SubscribeEvents = &Subscribe;
        t->UnsubscribeEvents = &Unsubscribe;
        t->Restore = &Restore;
        t->SetRevisionFloor = &SetFloor;
        t->ClaimMod = &ClaimMod;
        t->SetPlace = &SetPlace;
        t->SettleJob = &SettleJob;
        t->TravelFlags = &TravelFlags;
        return t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RevokeOwner(ulong owner) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<NativeStr, void*, void> fn, void* user, ulong* handle)
    {
        *handle = 1;
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong handle) => RoutineNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Restore(ulong owner, uint npc, NativeStr plan, ulong revision, uint flags, NativeStr reason,
        delegate* unmanaged[Cdecl]<RoutineNative.Result*, void*, void> done, void* user, ulong* ticket) => RoutineNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetFloor(ulong floor) => RoutineNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClaimMod(ulong owner, NativeStr mod)
    {
        Claims.Add(owner);
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlace(ulong owner, uint npc, NativeStr name, RoutineNative.Place* at)
    {
        SetPlaces.Add((owner, npc, name.ToString(), at != null));
        return RoutineNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SettleJob(ulong owner, uint npc, ulong invocation, uint why) => RoutineNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint TravelFlags() => RoutineNative.TravelGoTo | RoutineNative.TravelJob;

    // ---- setup ------------------------------------------------------------------------------------------------------

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly ModContext? _caller = HostAccess.Current;
    private readonly ServerPhase _phase = Lifecycle.Phase;
    private readonly Backend_ _backend = new();
    private readonly ModContext _mod, _other;
    private readonly Dictionary<EntityId, WorldPosition> _entities = new();
    private long _session = 1;

    private static readonly Villager Ada = new(new EntityId(4242), 7), Bram = new(new EntityId(4343), 8);
    private static readonly WorldPosition Market = new(10, 2, 5), Well = new(-4, 1, 12);
    private static readonly EntityId Chest = new(100), Shelf = new(101), Player = new(42), Wolf = new(43);
    private static readonly ItemId Log = new(55);

    public RoutineReadsTests()
    {
        SetPlaces.Clear();
        Claims.Clear();
        Backend.Current = _backend;
        Capabilities.Reset();
        Routines.ResetForTests();
        Lifecycle.Phase = ServerPhase.Running;
        RoutineTravelDriver.Session = () => _session;
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 1u);
        RoutineTravelDriver.PositionOf = e => _entities.TryGetValue(e, out var p) ? p : null;
        RoutineTravelDriver.Book = () => null;
        RoutineTravelDriver.Log = (_, _) => { };
        _entities[Player] = new WorldPosition(30, 0, 30);
        _mod = HostAccess.CreateContext(new ModInfo(ModId, ModId, "1", ""), 31, "");
        _other = HostAccess.CreateContext(new ModInfo(OtherId, OtherId, "1", ""), 32, "");
        HostAccess.Current = _mod;
    }

    public void Dispose()
    {
        Routines.ResetForTests();
        HostAccess.Current = _caller;
        Lifecycle.Phase = _phase;
        Backend.Current = _previous;
        Capabilities.Reset();
    }

    private static Task<RoutineJobOutcome> Done(RoutineJob _) => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);

    // ---- places -------------------------------------------------------------------------------------------------------

    [Fact]
    public void PlaceOf_reads_back_the_point_or_the_entity_SetPlace_set_and_nothing_after_ClearPlace()
    {
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        Assert.Empty(Routines.Places(Ada));

        Routines.SetPlace(Ada, "market", Market);
        Routines.SetPlace(Ada, "escort", Player);
        Assert.Equal(new RoutinePlace { At = Market }, Routines.PlaceOf(Ada, "market"));
        Assert.Equal(new RoutinePlace { Target = Player }, Routines.PlaceOf(Ada, "escort"));
        Assert.Equal("Point (10.0, 2.0, 5.0)", Routines.PlaceOf(Ada, "market")!.DisplayName);
        Assert.Equal("Follows entity 42", Routines.PlaceOf(Ada, "escort")!.DisplayName);

        // the entity as SetPlace took it, also when Kiln could not capture it (kiln.routines has the place as TargetGone)
        RoutineTravelDriver.Capture = (_, _) => null;
        Routines.SetPlace(Ada, "hunt", Wolf);
        Assert.Equal(new RoutinePlace { Target = Wolf }, Routines.PlaceOf(Ada, "hunt"));

        var all = Routines.Places(Ada);
        Assert.Equal(["escort", "hunt", "market"], all.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new RoutinePlace { At = Market }, all["market"]);

        // set again: the last one; a point after a follow, a follow after a point
        Routines.SetPlace(Ada, "escort", Well);
        Routines.SetPlace(Ada, "market", Player);
        Assert.Equal(new RoutinePlace { At = Well }, Routines.PlaceOf(Ada, "escort"));
        Assert.Equal(new RoutinePlace { Target = Player }, Routines.PlaceOf(Ada, "market"));

        Routines.ClearPlace(Ada, "market");
        Routines.ClearPlace(Ada, "hunt");
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        Assert.Null(Routines.PlaceOf(Ada, "hunt"));
        Assert.Equal(["escort"], Routines.Places(Ada).Keys);

        // by villager and by name: nothing else answers
        Assert.Empty(Routines.Places(Bram));
        Assert.Null(Routines.PlaceOf(Ada, "Escort"));
        Assert.Throws<ArgumentNullException>(() => Routines.PlaceOf(Ada, null!));
        Assert.Throws<ArgumentNullException>(() => Routines.PlaceOf(null!, "market"));
        Assert.Throws<ArgumentNullException>(() => Routines.Places(null!));
        Assert.True(SetPlaces.Count >= 6);  // the dos reached the table (the reads add nothing to it)
        var sent = SetPlaces.Count;
        _ = Routines.Places(Ada);
        _ = Routines.PlaceOf(Ada, "escort");
        Assert.Equal(sent, SetPlaces.Count);
    }

    [Fact]
    public void Each_mod_reads_its_own_places_and_stations()
    {
        Routines.SetPlace(Ada, "home", Market);
        Routines.DefineStation("mill", new RoutineStation { Spots = [Market], Work = Done });
        HostAccess.Current = _other;
        Assert.Null(Routines.PlaceOf(Ada, "home"));
        Assert.Empty(Routines.Places(Ada));
        Assert.Null(Routines.Station("mill"));
        Assert.Empty(Routines.Stations);
        Routines.SetPlace(Ada, "home", Well);
        Routines.DefineStation("mill", new RoutineStation { Spots = [Well, Market], Work = Done });
        Assert.Equal(new RoutinePlace { At = Well }, Routines.PlaceOf(Ada, "home"));
        Assert.Equal(2, Routines.Station("mill")!.Spots.Count);
        HostAccess.Current = _mod;
        Assert.Equal(new RoutinePlace { At = Market }, Routines.PlaceOf(Ada, "home"));
        Assert.Equal([Market], Routines.Station("mill")!.Spots);
    }

    // ---- stations -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Station_reads_back_what_DefineStation_took_as_a_copy_and_nothing_after_RemoveStation()
    {
        Assert.Null(Routines.Station("mill"));
        Assert.Empty(Routines.Stations);

        Func<RoutineJob, Task<RoutineJobOutcome>> work = Done;
        var spots = new List<WorldPosition> { Market, Well };
        var needs = new List<RoutineStock> { new(Chest, Log, 2) };
        var room = new List<RoutineRoom> { new(Shelf, 1, InventoryCategory.Generic) };
        Routines.DefineStation("mill", new RoutineStation { Spots = spots, Needs = needs, Room = room, Work = work });
        Routines.DefineStation("oven", new RoutineStation { Spots = [Well], Work = Done });

        var mill = Routines.Station("mill")!;
        Assert.Equal(spots, mill.Spots);
        Assert.Equal(needs, mill.Needs);
        Assert.Equal(room, mill.Room);
        Assert.Same(work, mill.Work);
        Assert.Equal("Station of 2 spots", mill.DisplayName);
        Assert.Equal(["mill", "oven"], Routines.Stations.Keys.Order(StringComparer.Ordinal));

        // Define took a copy, and each read is one: changing either list changes nothing in Kiln
        spots.Add(new WorldPosition(1, 1, 1));
        needs.Clear();
        ((WorldPosition[])mill.Spots)[0] = new WorldPosition(9, 9, 9);
        var again = Routines.Station("mill")!;
        Assert.Equal([Market, Well], again.Spots);
        Assert.Equal([new RoutineStock(Chest, Log, 2)], again.Needs);

        // defined again: the new one
        Routines.DefineStation("mill", new RoutineStation { Spots = [Well], Work = Done });
        Assert.Equal([Well], Routines.Station("mill")!.Spots);
        Assert.Empty(Routines.Station("mill")!.Needs);

        Assert.True(Routines.RemoveStation("mill"));
        Assert.Null(Routines.Station("mill"));
        Assert.Equal(["oven"], Routines.Stations.Keys);
        Assert.Null(Routines.Station("Oven"));
        Assert.Throws<ArgumentNullException>(() => Routines.Station(null!));
        Assert.Throws<ArgumentNullException>(() => Routines.RemoveStation(null!));
    }

    // ---- lifetime, threads, mods ----------------------------------------------------------------------------------------

    [Fact]
    public void Nothing_reads_back_once_the_world_stopped_or_the_mod_unloaded()
    {
        Routines.SetPlace(Ada, "market", Market);
        Routines.DefineStation("mill", new RoutineStation { Spots = [Market], Work = Done });

        // the world stops: its values are not answered (kiln.routines drops them; Kiln clears them at the next session)
        Lifecycle.Phase = ServerPhase.Stopping;
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        Assert.Empty(Routines.Places(Ada));
        Assert.Null(Routines.Station("mill"));
        Assert.Empty(Routines.Stations);
        Lifecycle.Phase = ServerPhase.Idle;
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        // the next world: still nothing of the last one
        _session = 2;
        Lifecycle.Phase = ServerPhase.Running;
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        Assert.Null(Routines.Station("mill"));
        Routines.SetPlace(Ada, "market", Well);
        Assert.Equal(new RoutinePlace { At = Well }, Routines.PlaceOf(Ada, "market"));

        // the mod unloads: its places and stations go with it
        Routines.DefineStation("mill", new RoutineStation { Spots = [Market], Work = Done });
        _mod.Retire();
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        Assert.Null(Routines.Station("mill"));
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_neither_changes_nor_reads_what_its_next_load_set()
    {
        // the mod unloads and loads again (the same id, a new owner); the new load sets a place and a station
        _mod.Retire();
        var next = HostAccess.CreateContext(new ModInfo(ModId, ModId, "1", ""), 33, "");
        HostAccess.Current = next;
        Routines.SetPlace(Ada, "home", Well);
        Routines.DefineStation("mill", new RoutineStation { Spots = [Well], Work = Done });
        var sent = SetPlaces.Count;
        var claims = Claims.Count;

        // an await of the unloaded load resumes: CurrentMod is still that load. Its calls do nothing
        HostAccess.Current = _mod;
        Routines.SetPlace(Ada, "market", Market);
        Routines.SetPlace(Ada, "escort", Player);
        Routines.ClearPlace(Ada, "home");
        Routines.DefineStation("oven", new RoutineStation { Spots = [Market], Work = Done });
        Assert.False(Routines.RemoveStation("mill"));
        Assert.False(Routines.SettleJob(Ada, 1, RoutineJobOutcome.Done));
        Assert.Equal(sent, SetPlaces.Count);  // nothing reached kiln.routines
        Assert.Equal(claims, Claims.Count);  // and its gone owner was not named for the mod again
        // its reads: its places and stations went with it, and the next load's are not its own
        Assert.Null(Routines.PlaceOf(Ada, "home"));
        Assert.Empty(Routines.Places(Ada));
        Assert.Null(Routines.Station("mill"));
        Assert.Empty(Routines.Stations);

        // the next load holds what it set, and nothing of the late calls
        HostAccess.Current = next;
        Assert.Equal(["home"], Routines.Places(Ada).Keys);
        Assert.Equal(new RoutinePlace { At = Well }, Routines.PlaceOf(Ada, "home"));
        Assert.Equal(["mill"], Routines.Stations.Keys);
    }

    [Fact]
    public void The_reads_keep_the_dos_thread_rule_need_mod_code_and_no_capability()
    {
        _backend.Tick = false;
        Assert.Throws<InvalidOperationException>(() => Routines.PlaceOf(Ada, "market"));
        Assert.Throws<InvalidOperationException>(() => Routines.Places(Ada));
        Assert.Throws<InvalidOperationException>(() => Routines.Station("mill"));
        Assert.Throws<InvalidOperationException>(() => Routines.Stations);
        _backend.Tick = true;
        HostAccess.Current = null;
        Assert.Throws<InvalidOperationException>(() => Routines.PlaceOf(Ada, "market"));
        Assert.Throws<InvalidOperationException>(() => Routines.Stations);
        HostAccess.Current = _mod;
        // no kiln.routines here: the dos throw naming the capability, the reads answer nothing
        _backend.Table = false;
        Routines.ResetForTests();
        Assert.Throws<KilnUnavailableException>(() => Routines.SetPlace(Ada, "market", Market));
        Assert.Null(Routines.PlaceOf(Ada, "market"));
        Assert.Empty(Routines.Places(Ada));
        Assert.Null(Routines.Station("mill"));
        Assert.Empty(Routines.Stations);
    }
}
