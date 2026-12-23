// SPDX-License-Identifier: MIT
// Villager routine travel and jobs (since 1.0) with no game: the goTo and job documents against kiln.routines' own
// constants (native/services/routines/tests/routines_test.cpp kTravelCanonical, written there by hand), and the managed
// driver (RoutineTravelDriver) over fakes of kiln.routines' set_place/settle_job, the clock, inventories and the leash:
// places that follow an entity, seats and reservations with workers at once, the work time, the effect exactly once
// across replays of the Working event, an interruption, a lost stop event and a restart, and the leash.
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Kiln.BlockTests;

public sealed class RoutineTravelTests : IDisposable
{
    private const string Mod = "routine-travel";

    // native/services/routines/tests/routines_test.cpp kTravelCanonical: the same plan, written there by hand
    private const string NativeCanonical =
        """{"fallback":{"kind":"idle"},"format":1,"planVersion":1,"windows":[{"allDay":false,"endMinute":720,"priority":0,"startMinute":360,"task":{"heightMm":1500,"kind":"goTo","place":"market","radiusMm":3000}},{"allDay":false,"endMinute":1080,"priority":0,"startMinute":720,"task":{"heightMm":1000,"kind":"job","radiusMm":2000,"station":"mill","workMinutes":90}}]}""";

    private static readonly RoutineBlock Travel = new()
    {
        Version = 1,
        Windows = [new RoutineWindow(360, 720, new GoToTask { Place = "market", Radius = 3, Height = 1.5 }), new RoutineWindow(720, 1080, new JobTask { Station = "mill", Radius = 2, Height = 1, Minutes = 90 })],
        Fallback = new IdleTask(),
    };

    // ---- fakes -----------------------------------------------------------------------------------------------------------

    private readonly List<(uint Npc, string Name, WorldPosition? At, uint Why)> _places = [];
    private readonly List<(uint Npc, ulong Invocation, uint Why)> _settles = [];
    private readonly Dictionary<(EntityId, ItemId), int> _stock = new();
    private readonly Dictionary<EntityId, int> _free = new();
    private readonly Dictionary<uint, (ulong Invocation, RoutineTaskState State)> _tasks = new();
    private readonly Dictionary<EntityId, WorldPosition> _entities = new();
    private readonly RoutineBook _book = new();
    private readonly FakeLeash _leash = new();
    private readonly ModContext _mod = new(new ModInfo(Mod, "Routine test", "1.0.0", Path.GetTempPath()), new Logger(7), Path.GetTempPath()) { Owner = 7 };
    private double _minute = 800;
    private uint _counter;

    private sealed class FakeLeash : IRoutineLeash
    {
        public double Leash = 20;
        public WorldPosition? HomeAt = new(0, 0, 0);
        public readonly List<(uint Npc, double Metres)> Widens = [];
        public readonly List<uint> Narrows = [];
        public double Of(Villager v) => Leash;
        public bool Widen(Villager v, double metres)
        {
            Widens.Add((v.NpcId, metres));
            return true;
        }
        public void NarrowAll() => Narrows.Add(0);
        public bool Narrow(Villager v)
        {
            Narrows.Add(v.NpcId);
            return true;
        }
        public WorldPosition? Home(Villager v) => HomeAt;
    }

    private static readonly EntityId Chest = new(100), Shelf = new(101);
    private static readonly ItemId Log = new(55);
    private static readonly WorldPosition SpotA = new(10, 0, 0), SpotB = new(12, 0, 0);

    public RoutineTravelTests()
    {
        RoutineRegistry.Forget(Mod);
        RoutineTravelDriver.Forget();
        Fakes();
    }

    public void Dispose()
    {
        RoutineTravelDriver.Forget();
        RoutineRegistry.Forget(Mod);
    }

    private void Fakes()
    {
        RoutineTravelDriver.Testing = true;
        RoutineTravelDriver.Flags = () => RoutineNative.TravelGoTo | RoutineNative.TravelJob;
        RoutineTravelDriver.Place = (owner, npc, name, at, why) =>
        {
            Assert.Equal(7ul, owner);
            if (RoutineTravelDriver.Flags() == 0) return RoutineNative.Unavailable;  // travel_ready gates clears too
            _places.Add((npc, name, at, why));
            return RoutineNative.Ok;
        };
        RoutineTravelDriver.Settle = (owner, npc, invocation, why) =>
        {
            _settles.Add((npc, invocation, why));
            return RoutineNative.Ok;
        };
        RoutineTravelDriver.Clock = () => (_minute, _counter);
        RoutineTravelDriver.TaskOf = (npc, forWork) => _tasks.TryGetValue(npc, out var t) &&
            !(forWork && _settles.Any(s => s.Npc == npc && s.Invocation == t.Invocation)) ? t : null;
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 1u);
        RoutineTravelDriver.PositionOf = e => _entities.TryGetValue(e, out var p) ? p : null;
        RoutineTravelDriver.StockOf = (e, item) => _stock.TryGetValue((e, item), out var n) ? n : 0;
        RoutineTravelDriver.FreeOf = (e, _) => _free.TryGetValue(e, out var n) ? n : 0;
        RoutineTravelDriver.Book = () => _book;
        RoutineTravelDriver.Session = () => 1;
        RoutineTravelDriver.Leash = _leash;
        RoutineTravelDriver.VillagerOf = npc => new Villager(new EntityId(1000 + npc), npc);
        RoutineTravelDriver.Log = (_, _) => { };
    }

    private RoutinePlan Assign(RoutineBlock block, params uint[] npcs)
    {
        var plan = RoutineCompiler.Plan("routine day", Mod, "day", block);
        RoutineRegistry.Add(new RoutineDefinition(Mod, "day", RoutineIdentity.Guid(Mod, "day"), plan, block));
        foreach (var npc in npcs) _book.Record(npc, Mod, plan, manualSuspended: false, revision: npc);
        return plan;
    }

    private void Step(double minutes = 0)
    {
        _minute = (_minute + minutes) % 1440;
        RoutineTravelDriver.Step();
    }

    private static RoutineTaskChangedEvent Task(uint npc, ulong invocation, RoutineTask task, RoutineTaskState from, RoutineTaskState to, string? reason = null) =>
        new(npc, $"{Mod}:day", 1, npc, invocation, task, from, to, reason, false);

    private static readonly JobTask Mill = new() { Station = "mill", Radius = 2, Height = 1, Minutes = 30 };

    private static RoutineBlock Mills(int start = 0, int end = 0, bool allDay = true) => new()
    {
        Version = 1,
        Windows = [new RoutineWindow(start, end, Mill, AllDay: allDay)],
        Fallback = new IdleTask(),
    };

    [Fact]
    public unsafe void Travel_requires_the_full_appended_table_and_every_member()
    {
        RoutineNative.Table table = default;
        Assert.Equal(136, sizeof(RoutineNative.Table));
        Assert.Equal(24, sizeof(RoutineNative.Place));
        Assert.Equal(112, (byte*)&table.SetPlace - (byte*)&table);
        Assert.Equal(120, (byte*)&table.SettleJob - (byte*)&table);
        Assert.Equal(128, (byte*)&table.TravelFlags - (byte*)&table);
        // Fill the pointers with non-null sentinels. Never call them.
        new Span<byte>(&table, sizeof(RoutineNative.Table)).Fill(1);
        foreach (var size in new uint[] { 64, 88, 112, 120, 128, 135 })
        {
            table.Header.Size = size;
            Assert.Equal(0u, RoutineNative.Travel(&table));
        }
        table.Header.Size = (uint)sizeof(RoutineNative.Table);
        Assert.True(RoutineNative.HasTravel(&table));
        table.SettleJob = null;
        Assert.False(RoutineNative.HasTravel(&table));
    }

    [Fact]
    public void Synchronous_takes_do_not_count_a_spent_reservation_against_the_next_worker()
    {
        Assign(Mills(), 1, 2);
        _stock[(Chest, Log)] = 2;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB], Needs = [new RoutineStock(Chest, Log, 1)],
            Work = _ =>
            {
                --_stock[(Chest, Log)];
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        foreach (uint id in new uint[] { 1, 2 })
        {
            _tasks[id] = (id, RoutineTaskState.Working);
            RoutineTravelDriver.Observe(Task(id, id, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        }
        Step(30);
        Assert.Equal(0, _stock[(Chest, Log)]);
        Assert.Equal(2, _settles.Count);
    }

    // ---- the documents ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_travel_plan_hashes_as_kiln_routines_does_and_reads_back_from_its_wire_in_any_order()
    {
        var plan = RoutineCompiler.Plan("routine travel", Mod, "travel", Travel);
        Assert.Equal(NativeCanonical, Encoding.UTF8.GetString(plan.Canonical()));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(NativeCanonical))), plan.ContentHash);
        Assert.Equal(new PlanWindow(360, 720, false, 0, RoutineKind.GoTo, "market", 3000, 1500), plan.Windows[0]);
        Assert.Equal(new PlanWindow(720, 1080, false, 0, RoutineKind.Job, "mill", 2000, 1000, 90), plan.Windows[1]);

        var back = RoutinePlan.Parse(plan.Wire);
        Assert.Equal(plan.ContentHash, back.ContentHash);
        Assert.Equal(plan.Wire, back.Wire);
        // the members of a travel task in another order (as native's own test writes them)
        var shuffled = plan.Wire.Replace("""{"kind":"job","station":"mill","radiusMm":2000,"heightMm":1000,"workMinutes":90}""",
            """{"workMinutes":90,"station":"mill","kind":"job","heightMm":1000,"radiusMm":2000}""");
        Assert.NotEqual(plan.Wire, shuffled);
        Assert.Equal(plan.ContentHash, RoutinePlan.Parse(shuffled).ContentHash);
        // another radius is another plan
        Assert.Contains("contentHash", Assert.Throws<FormatException>(() => RoutinePlan.Parse(plan.Wire.Replace("\"radiusMm\":3000", "\"radiusMm\":3001"))).Message);
    }

    [Fact]
    public void A_data_file_cannot_change_the_task_kind_with_a_duplicate_member()
    {
        Assert.Throws<System.Text.Json.JsonException>(() => BlockJson.Parse<RoutineBlock>("""
            { "version": 1, "fallback": { "kind": "idle" }, "windows": [
              { "startMinute": 360, "endMinute": 720, "task": { "kind": "job", "kind": "goTo", "place": "market", "radius": 3, "height": 1.5 } } ] }
            """));
    }

    [Fact]
    public void A_data_file_names_the_place_and_the_measure_in_metres()
    {
        var block = BlockJson.Parse<RoutineBlock>("""
            { "version": 1, "fallback": { "kind": "idle" }, "windows": [
              { "startMinute": 360, "endMinute": 720, "task": { "kind": "goTo", "place": "market", "radius": 3, "height": 1.5 } },
              { "startMinute": 720, "endMinute": 1080, "task": { "kind": "job", "station": "mill", "radius": 2, "height": 1, "minutes": 90 } } ] }
            """);
        Assert.Equal(new GoToTask { Place = "market", Radius = 3, Height = 1.5 }, block.Windows[0].Task);
        Assert.Equal(new JobTask { Station = "mill", Radius = 2, Height = 1, Minutes = 90 }, block.Windows[1].Task);
        Assert.Equal("Go to market", ((GoToTask)block.Windows[0].Task).DisplayName);
        Assert.Equal("Work at mill", ((JobTask)block.Windows[1].Task).DisplayName);
        Assert.Equal(NativeCanonical, Encoding.UTF8.GetString(RoutineCompiler.Plan("routine travel", Mod, "travel", block).Canonical()));
    }

    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(1e-8, -1e-8, 0, false)]  // within FLT_EPSILON on every axis: the game's "no point"
    [InlineData(1e-6, 0, 0, true)]
    [InlineData(double.NaN, 0, 0, false)]
    [InlineData(1e39, 0, 0, false)]      // not a float
    [InlineData(-3, 12.5, 400, true)]
    public void A_place_is_a_point_the_game_walks_to(double x, double y, double z, bool walkable) =>
        Assert.Equal(walkable, RoutineTravelDriver.Walkable(new WorldPosition(x, y, z)));

    // ---- stations --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Workers_at_once_take_free_spots_and_wait_for_stock_and_spots_and_one_effect_ends_each_job()
    {
        Assign(Mills(), 1, 2, 3);
        _stock[(Chest, Log)] = 3;
        _free[Shelf] = 5;
        var effects = new List<RoutineJob>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Needs = [new RoutineStock(Chest, Log, 2)],
            Room = [new RoutineRoom(Shelf, 1)],
            Work = job =>
            {
                effects.Add(job);
                _stock[(Chest, Log)] -= 2;  // the mod's effect takes what the job reserved
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });

        Step();
        // villager 1: the first spot and the stock; 2: the second spot, but 3 logs hold one job; 3: no spot
        Assert.Equal([(1u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), (2u, "mill", null, RoutineNative.WhyNoIngredients),
            (3u, "mill", null, RoutineNative.WhyStationBusy)], _places);
        _places.Clear();
        Step();
        Assert.Empty(_places);  // nothing changed: nothing sent again

        // kiln.routines has him there: Working under invocation 11
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(10);
        Step(10);
        Assert.Empty(effects);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Working, RoutineTaskState.Working));  // the same job seen again
        Step(10);
        var job = Assert.Single(effects);
        Assert.Equal((1u, "mill", 0, 11ul, false), (job.NpcId, job.Station, job.Spot, job.Invocation, job.Replay));
        Assert.Equal([(1u, 11ul, RoutineNative.WhyNone)], _settles);
        Assert.Empty(_book.Jobs);  // the effect ended: nothing to replay
        // His next turn goes behind the worker already waiting. The newly seated worker still needs two logs.
        Assert.Equal([(1u, "mill", (WorldPosition?)null, RoutineNative.WhyStationBusy)], _places);

        // the job's events again, and more time: no second effect, no second settle
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Working, RoutineTaskState.Completed));
        Step(60);
        Assert.Single(effects);
        Assert.Single(_settles);

        Assert.Contains((3u, "mill", (WorldPosition?)null, RoutineNative.WhyNoIngredients), _places);
        // Logs come back. Worker 3 takes the first spot and worker 2 keeps the second.
        _places.Clear();
        _stock[(Chest, Log)] = 4;
        Step();
        Assert.Equal([(2u, "mill", (WorldPosition?)SpotB, RoutineNative.WhyNone), (3u, "mill", SpotA, RoutineNative.WhyNone)], _places.OrderBy(p => p.Npc));
    }

    [Fact]
    public void Two_finishes_with_one_waiter_do_not_reaim_before_the_results_are_published()
    {
        Assign(Mills(), 1, 2, 3);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        Step();
        foreach (uint id in new uint[] { 1, 2 })
        {
            _tasks[id] = (id, RoutineTaskState.Working);
            RoutineTravelDriver.Observe(Task(id, id, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        }
        Step(30);
        Assert.Equal(2, _settles.Count);
        _places.Clear();
        // Native Pre has taken both results. The host refreshes seats before late Pre verifies the original aims.
        Step();
        Assert.Contains((3u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places);
        Assert.DoesNotContain(_places, p => p.Npc != 3 && p.At != null);
        foreach (uint id in new uint[] { 1, 2 })
        {
            _tasks[id] = (id, RoutineTaskState.Completed);
            RoutineTravelDriver.Observe(Task(id, id, Mill, RoutineTaskState.Working, RoutineTaskState.Completed));
        }
        Step();
        Assert.Contains((1u, "mill", (WorldPosition?)SpotB, RoutineNative.WhyNone), _places);
        Assert.Equal(2, _settles.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replenishment_does_not_replace_the_aim_of_a_pending_settlement(bool room)
    {
        Assign(Mills(), 1);
        _free[Shelf] = _stock[(Chest, Log)] = 1;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Needs = room ? [] : [new(Chest, Log, 1)],
            Room = room ? [new(Shelf, 1)] : [],
            Work = _ =>
            {
                _free[Shelf] = _stock[(Chest, Log)] = 0;
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        Assert.Equal(room ? RoutineNative.WhyNoOutputSpace : RoutineNative.WhyNoIngredients, _places.Last().Why);
        _places.Clear();
        _free[Shelf] = _stock[(Chest, Log)] = 1;
        Step();
        Assert.Empty(_places);  // re-sending even the same coordinates would replace the serial
        _tasks[1] = (11, RoutineTaskState.Completed);
        Step();  // a dropped Post event must not leave the worker stuck
        Assert.Equal(SpotA, Assert.Single(_places).At);
        Assert.Single(_settles);
    }

    [Fact]
    public void Output_room_is_reserved_across_workers()
    {
        Assign(Mills(), 1, 2);
        _free[Shelf] = 3;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Room = [new RoutineRoom(Shelf, 2)],
            Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        Step();
        Assert.Equal([(1u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), (2u, "mill", null, RoutineNative.WhyNoOutputSpace)], _places);
    }

    [Fact]
    public void A_failed_walk_yields_the_only_spot_and_a_teleport_retry_cannot_monopolize_it()
    {
        Assign(Mills(), 1, 2);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => throw new InvalidOperationException("Nobody arrived"),
        });
        Step();
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.None, RoutineTaskState.Chosen));
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Chosen, RoutineTaskState.Started));
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Refused, "Unreachable"));
        Step();
        Assert.Equal((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places.Last());
        RoutineTravelDriver.Observe(Task(2, 12, Mill, RoutineTaskState.None, RoutineTaskState.Chosen));
        RoutineTravelDriver.Observe(Task(2, 12, Mill, RoutineTaskState.Chosen, RoutineTaskState.Refused, "Teleported"));
        Step();
        Assert.Equal((1u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places.Last());
        _places.Clear();
        // An old refusal cannot take the spot from the new approach.
        RoutineTravelDriver.Observe(Task(1, 13, Mill, RoutineTaskState.None, RoutineTaskState.Chosen));
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Refused, "Unreachable"));
        Step();
        Assert.Empty(_places);
        Assert.Empty(_settles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_safety_interrupt_on_the_way_releases_the_last_item_or_output_slot(bool item)
    {
        Assign(Mills(), 1, 2);
        _stock[(Chest, Log)] = 1;
        _free[Shelf] = 1;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Needs = item ? [new(Chest, Log, 1)] : [],
            Room = item ? [] : [new(Shelf, 1)],
            Work = _ => throw new InvalidOperationException("Nobody arrived"),
        });
        Step();
        Assert.Equal(item ? RoutineNative.WhyNoIngredients : RoutineNative.WhyNoOutputSpace, _places.Last().Why);
        _places.Clear();
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Chosen, RoutineTaskState.Started));
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Suspended, "SafetyInterrupt"));
        Step();
        Assert.Contains((2u, "mill", (WorldPosition?)SpotB, RoutineNative.WhyNone), _places);
        Assert.Empty(_settles);
    }

    [Fact]
    public void An_interrupted_job_has_no_effect_and_its_reservation_goes_to_the_next_job()
    {
        Assign(Mills(), 1);
        _stock[(Chest, Log)] = 2;
        var effects = 0;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Needs = [new RoutineStock(Chest, Log, 2)],
            Work = _ =>
            {
                effects++;
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(20);
        // a manual command: kiln.routines suspends it
        _tasks[1] = (11, RoutineTaskState.Suspended);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Working, RoutineTaskState.Suspended, "Interrupted"));
        Step(60);
        Assert.Equal(0, effects);
        Assert.Empty(_settles);
        Assert.Single(_places);  // the spot stays his place, the 2 logs his: nothing sent again

        // he is back at work under a new invocation: its time starts at 0
        _tasks[1] = (12, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 12, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(20);
        Assert.Equal(0, effects);
        Step(10);
        Assert.Equal(1, effects);
        Assert.Equal([(1u, 12ul, RoutineNative.WhyNone)], _settles);
    }

    [Fact]
    public void A_job_kiln_routines_no_longer_has_at_work_never_gets_its_effect()
    {
        Assign(Mills(), 1);
        var effects = 0;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Work = _ =>
            {
                effects++;
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        // its stop event was lost (more than 16 changes in a step): kiln.routines has him on another task
        _tasks[1] = (14, RoutineTaskState.Started);
        Step(40);
        Assert.Equal(0, effects);
        Assert.Empty(_settles);
    }

    [Fact]
    public void Only_verified_minutes_of_the_current_assignment_count_across_midnight_and_a_clock_change()
    {
        Assign(Mills(), 1);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        _minute = 1400;
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(new RoutineTaskChangedEvent(1, $"{Mod}:day", 1, 7, 11, Mill,
            RoutineTaskState.Started, RoutineTaskState.Working, null, false));
        Step(30);
        Assert.Empty(_settles);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(15);  // crosses midnight
        _counter++;
        Step(60);  // a set, no time worked
        _tasks.Clear();
        Step(14);  // no proof
        _tasks[1] = (11, RoutineTaskState.Working);
        Step(1);
        Assert.Empty(_settles);
        Step(14);
        Assert.Single(_settles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_callback_changing_the_clock_or_losing_travel_stops_the_next_worker(bool loseTravel)
    {
        Assign(Mills(), 1, 2);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Work = _ =>
            {
                if (loseTravel) RoutineTravelDriver.Flags = () => 0;
                else ++_counter;
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        foreach (var npc in new uint[] { 1, 2 })
        {
            _tasks[npc] = (npc, RoutineTaskState.Working);
            RoutineTravelDriver.Observe(Task(npc, npc, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        }
        Step(30);
        Assert.Single(_settles);
        RoutineTravelDriver.Flags = () => RoutineNative.TravelJob;
        Step(120);
        Assert.Single(_settles);
        Step(30);
        Assert.Equal(2, _settles.Count);
    }

    [Fact]
    public void Clock_loss_between_workers_cannot_credit_the_unobserved_interval()
    {
        Assign(Mills(), 1, 2);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Work = _ =>
            {
                RoutineTravelDriver.Clock = () => null;
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        foreach (var npc in new uint[] { 1, 2 })
        {
            _tasks[npc] = (npc, RoutineTaskState.Working);
            RoutineTravelDriver.Observe(Task(npc, npc, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        }
        Step(30);
        Assert.Single(_settles);
        RoutineTravelDriver.Clock = () => (_minute, _counter);
        Step(120);
        Assert.Single(_settles);
        Step(30);
        Assert.Equal(2, _settles.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replay_recovers_before_seating_when_a_service_returns(bool missingBook)
    {
        Assign(Mills(), 1, 2);
        var id = Guid.NewGuid();
        _book.Jobs.Add(new SavedJob { Id = id, Mod = Mod, Station = "mill", NpcId = 2 });
        if (missingBook)
        {
            RoutineTravelDriver.Restored(_book);
            RoutineTravelDriver.Book = () => null;
        }
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        var calls = new List<RoutineJob>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Work = j => { calls.Add(j); return pending.Task; },
        });
        if (!missingBook)
        {
            RoutineTravelDriver.Flags = () => 0;
            RoutineTravelDriver.Restored(_book);
        }
        Assert.Empty(calls);
        RoutineTravelDriver.Book = () => _book;
        RoutineTravelDriver.Flags = () => RoutineNative.TravelJob;
        Step();
        Step();
        var replay = Assert.Single(calls);
        Assert.True(replay.Replay);
        Assert.Equal(id, replay.Id);
        Assert.DoesNotContain(_places, p => p.At != null);
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        Step();
        Assert.Single(calls);
        Assert.Empty(_book.Jobs);
        Assert.Contains(_places, p => p.At == SpotA && p.Npc == 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replay_stops_when_the_first_callback_loses_the_book_or_travel(bool loseBook)
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _book.Jobs.Add(new SavedJob { Id = first, Mod = Mod, Station = "mill", NpcId = 1 });
        _book.Jobs.Add(new SavedJob { Id = second, Mod = Mod, Station = "mill", NpcId = 2, Spot = 1 });
        var calls = new List<Guid>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Work = j =>
            {
                calls.Add(j.Id);
                if (j.Id == first)
                {
                    if (loseBook) RoutineTravelDriver.Book = () => null;
                    else RoutineTravelDriver.Flags = () => 0;
                }
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        RoutineTravelDriver.Restored(_book);
        Step();
        Assert.Equal([first], calls);
        Assert.Equal(second, Assert.Single(_book.Jobs).Id);
        RoutineTravelDriver.Book = () => _book;
        RoutineTravelDriver.Flags = () => RoutineNative.TravelJob;
        Step();
        Step();
        Assert.Equal([first, second], calls);
        Assert.Empty(_book.Jobs);
    }

    // The mill opens before the previous window's oven returns. Its effect is still in the save.
    private SavedJob StartMillBeforeRecovery(RoutineStation mill, uint savedWorker = 1, int minutes = 30)
    {
        var saved = new SavedJob { Id = Guid.NewGuid(), Mod = Mod, Station = "oven", NpcId = savedWorker };
        _book.Jobs.Add(saved);
        RoutineTravelDriver.Restored(_book);
        RoutineTravelDriver.Define(_mod, "mill", mill);
        Step();
        Assert.Contains((1u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places);
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(minutes);
        return saved;
    }

    [Fact]
    public void A_late_replay_cannot_take_a_worker_with_an_effect_in_flight()
    {
        Assign(Mills(), 1, 2);
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        var recovery = new TaskCompletionSource<RoutineJobOutcome>();
        var calls = new List<RoutineJob>();
        var saved = StartMillBeforeRecovery(new RoutineStation
        {
            Spots = [SpotA],
            Work = job => { calls.Add(job); return pending.Task; },
        });
        Assert.False(Assert.Single(calls).Replay);

        RoutineTravelDriver.Define(_mod, "oven", new RoutineStation
        {
            Spots = [SpotB],
            Work = job => { calls.Add(job); return recovery.Task; },
        });
        Step();
        Assert.Single(calls);
        Assert.Contains(saved, _book.Jobs);
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        Step();
        Assert.Equal(2, calls.Count);
        Assert.Equal((saved.Id, 1u, true, 0ul), (calls[1].Id, calls[1].NpcId, calls[1].Replay, calls[1].Invocation));
        Assert.Contains((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places);
        recovery.SetResult(RoutineJobOutcome.Done);
        Step();
        Assert.Empty(_book.Jobs);
        Assert.Single(_settles);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public void A_late_replay_releases_the_workers_unstarted_reservation()
    {
        Assign(Mills(), 1, 2);
        var recovery = new TaskCompletionSource<RoutineJobOutcome>();
        var calls = new List<RoutineJob>();
        _stock[(Chest, Log)] = 1;
        var saved = StartMillBeforeRecovery(new RoutineStation
        {
            Spots = [SpotA], Needs = [new(Chest, Log, 1)],
            Work = job => { calls.Add(job); return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done); },
        }, minutes: 15);
        RoutineTravelDriver.Define(_mod, "oven", new RoutineStation
        {
            Spots = [SpotB],
            Work = job => { calls.Add(job); return recovery.Task; },
        });
        Assert.Equal(saved.Id, Assert.Single(calls).Id);
        _places.Clear();
        Step(15);
        Assert.Single(calls);
        Assert.Empty(_settles);
        Assert.Contains((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places);
        Assert.DoesNotContain(_places, x => x.Npc == 1 && x.At != null);
        recovery.SetResult(RoutineJobOutcome.Done);
        Step();
        Assert.Empty(_book.Jobs);
    }

    [Fact]
    public void A_replay_takes_its_spot_back_from_a_worker_still_approaching()
    {
        Assign(Mills(), 1);
        var oven = new RoutineBlock { Windows = [new(0, 0, new JobTask { Station = "oven", Radius = 2, Height = 1, Minutes = 30 }, AllDay: true)] };
        var plan = RoutineCompiler.Plan("routine bread", Mod, "bread", oven);
        RoutineRegistry.Add(new RoutineDefinition(Mod, "bread", RoutineIdentity.Guid(Mod, "bread"), plan, oven));
        _book.Record(2, Mod, plan, manualSuspended: false, revision: 2);
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        var recovery = new TaskCompletionSource<RoutineJobOutcome>();
        var saved = StartMillBeforeRecovery(new RoutineStation { Spots = [SpotA], Work = _ => pending.Task });
        var calls = new List<RoutineJob>();
        RoutineTravelDriver.Define(_mod, "oven", new RoutineStation
        {
            Spots = [SpotB],
            Work = job => { calls.Add(job); return recovery.Task; },
        });
        Step();
        Assert.Empty(calls);
        Assert.Contains((2u, "oven", (WorldPosition?)SpotB, RoutineNative.WhyNone), _places);
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        _places.Clear();
        Step();
        Assert.Equal(saved.Id, Assert.Single(calls).Id);
        Assert.Contains((2u, "oven", (WorldPosition?)null, RoutineNative.WhyStationBusy), _places);
        Assert.DoesNotContain(_places, x => x.At == SpotB);
        recovery.SetResult(RoutineJobOutcome.Done);
        Step();
        Assert.Contains((2u, "oven", (WorldPosition?)SpotB, RoutineNative.WhyNone), _places);
        Assert.Empty(_book.Jobs);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    public void Late_recovery_respects_active_inventory_claims_without_requiring_a_second_payment(bool item, int available)
    {
        Assign(Mills(), 1);
        _stock[(Chest, Log)] = _free[Shelf] = available;
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        var calls = new List<RoutineJob>();
        var station = new RoutineStation
        {
            Spots = [SpotA],
            Needs = item ? [new(Chest, Log, 1)] : [],
            Room = item ? [] : [new(Shelf, 1)],
            Work = job =>
            {
                calls.Add(job);
                return job.Replay ? System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done) : pending.Task;
            },
        };
        var saved = StartMillBeforeRecovery(station, savedWorker: 2);
        Assert.False(Assert.Single(calls).Replay);
        RoutineTravelDriver.Define(_mod, "oven", station with { Spots = [SpotB] });
        Step();
        Assert.Equal(available, calls.Count);
        // The live effect spends its claim. A replay might already have paid before the save.
        _stock[(Chest, Log)] = _free[Shelf] = available - 1;
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        Step();
        Assert.Equal(2, calls.Count);
        Assert.Equal(saved.Id, calls[1].Id);
        Assert.True(calls[1].Replay);
        Assert.Single(_settles);
        Assert.Empty(_book.Jobs);
    }

    [Fact]
    public void Replay_serializes_conflicting_spots_but_keeps_independent_effects_concurrent()
    {
        var jobs = new List<RoutineJob>();
        var first = new TaskCompletionSource<RoutineJobOutcome>();
        foreach (var npc in new uint[] { 1, 2, 3 })
            _book.Jobs.Add(new SavedJob { Id = Guid.NewGuid(), Mod = Mod, Station = "mill", NpcId = npc, Spot = npc == 3 ? 1 : 0 });
        var waiting = _book.Jobs[1].Id;
        RoutineTravelDriver.Restored(_book);
        var station = new RoutineStation
        {
            Spots = [SpotA, SpotB],
            Work = j =>
            {
                jobs.Add(j);
                return j.NpcId == 1 ? first.Task : System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        };
        RoutineTravelDriver.Define(_mod, "mill", station);
        Step();
        RoutineTravelDriver.Define(_mod, "mill", station);
        Assert.Equal([1u, 3u], jobs.Select(j => j.NpcId));
        first.SetResult(RoutineJobOutcome.Done);
        Step();
        Step();
        Assert.Equal([1u, 3u, 2u], jobs.Select(j => j.NpcId));
        Assert.Equal(waiting, jobs.Last().Id);
        Assert.All(jobs, j => Assert.True(j.Replay));
        Assert.Empty(_book.Jobs);
        Assert.Empty(_settles);
    }

    [Fact]
    public void A_station_callback_can_remove_another_villagers_target_before_arrival()
    {
        Assign(Mills(), 1);
        _minute = 600;
        var route = RoutineCompiler.Plan("routine route", Mod, "route", Travel);
        RoutineRegistry.Add(new RoutineDefinition(Mod, "route", RoutineIdentity.Guid(Mod, "route"), route, Travel));
        _book.Record(2, Mod, route, false, 2);
        var target = new EntityId(77);
        var npc = new Villager(new EntityId(1002), 2);
        _entities[target] = SpotB;
        RoutineTravelDriver.Follow(_mod, npc, "market", target);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Work = _ =>
            {
                _entities.Remove(target);
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        Assert.Single(_settles);
        Assert.Equal(RoutineNative.WhyTargetGone, _places.Last(p => p.Npc == 2).Why);
    }

    [Fact]
    public void A_missing_clock_releases_the_seat_and_invalidates_even_an_identical_shadowed_point()
    {
        Assign(Mills(), 1);
        RoutineTravelDriver.Placed(_mod, new Villager(new EntityId(1001), 1), "mill", SpotA);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        Step();
        Assert.Equal([(1u, "mill", (WorldPosition?)null, RoutineNative.WhyNone), (1u, "mill", SpotA, RoutineNative.WhyNone)], _places);
        _places.Clear();
        RoutineTravelDriver.Clock = () => null;
        Step();
        Assert.Equal([(1u, "mill", (WorldPosition?)null, RoutineNative.WhyNone), (1u, "mill", SpotA, RoutineNative.WhyNone)], _places);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_station_losing_travel_cannot_supply_the_next_walks_point_or_busy_reason(bool explicitPoint)
    {
        Assign(new RoutineBlock
        {
            Windows = [new(720, 900, Mill), new(900, 1080, new GoToTask { Place = "mill", Radius = 2, Height = 1 })],
        }, 1, 2);
        if (explicitPoint)
            foreach (var id in new uint[] { 1, 2 })
                RoutineTravelDriver.Placed(_mod, new Villager(new EntityId(1000 + id), id), "mill", SpotB);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        Step();
        Assert.Equal(SpotA, _places.Last(p => p.Npc == 1).At);
        Assert.Equal(RoutineNative.WhyStationBusy, _places.Last(p => p.Npc == 2).Why);
        RoutineTravelDriver.Flags = () => 0;
        Step(100);
        RoutineTravelDriver.Flags = () => RoutineNative.TravelGoTo | RoutineNative.TravelJob;
        Step();
        foreach (var id in new uint[] { 1, 2 })
        {
            var point = _places.Last(p => p.Npc == id);
            Assert.Equal(explicitPoint ? SpotB : (WorldPosition?)null, point.At);
            Assert.Equal(RoutineNative.WhyNone, point.Why);
        }
        _places.Clear();
        Step();
        Assert.Empty(_places);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pending_station_clear_survives_undefine_only_in_its_own_world(bool changeWorld)
    {
        Assign(Mills(), 1);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        Step();
        Assert.Equal(SpotA, Assert.Single(_places).At);
        _places.Clear();
        RoutineTravelDriver.Flags = () => 0;
        Assert.True(RoutineTravelDriver.Undefine(Mod, "mill"));
        Step();
        Assert.Empty(_places);
        if (changeWorld) RoutineTravelDriver.Session = () => 2;
        RoutineTravelDriver.Flags = () => RoutineNative.TravelGoTo | RoutineNative.TravelJob;
        Step();
        Step();
        if (changeWorld) Assert.Empty(_places);
        else Assert.Equal((1u, "mill", (WorldPosition?)null, RoutineNative.WhyNone), Assert.Single(_places));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_completed_effect_retires_from_the_original_book_even_when_the_service_is_temporarily_unavailable(bool loseTravel)
    {
        Assign(Mills(), 1);
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation { Spots = [SpotA], Work = _ => pending.Task });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        Assert.Single(_book.Jobs);
        RoutineTravelDriver.Book = () => null;
        if (loseTravel) RoutineTravelDriver.Flags = () => 0;
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        Assert.Empty(_book.Jobs);
        if (loseTravel)
        {
            Assert.Equal(SpotA, _places.Last().At);  // the native clear was refused
            RoutineTravelDriver.Flags = () => RoutineNative.TravelGoTo | RoutineNative.TravelJob;
            Step();  // cleanup cannot depend on the book being readable again
        }
        Assert.Null(_places.Last().At);
        Assert.Single(_settles);
    }

    [Fact]
    public void A_failed_effect_settles_the_job_failed_and_its_outcome_names_the_reason()
    {
        Assign(Mills(), 1);
        var outcome = RoutineJobOutcome.NoOutputSpace;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Work = _ => outcome == RoutineJobOutcome.Failed ? throw new InvalidOperationException("boom") : System.Threading.Tasks.Task.FromResult(outcome),
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        outcome = RoutineJobOutcome.Failed;
        _tasks[1] = (12, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 12, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        Assert.Equal([(1u, 11ul, RoutineNative.WhyNoOutputSpace), (1u, 12ul, RoutineNative.WhyJobFailed)], _settles);
    }

    [Fact]
    public void An_effect_under_way_at_a_save_is_replayed_once_with_its_id_after_a_restart()
    {
        Assign(Mills(), 1);
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        var calls = new List<RoutineJob>();
        RoutineStation Station(Func<RoutineJob, Task<RoutineJobOutcome>> work) => new() { Spots = [SpotA], Work = work };
        RoutineTravelDriver.Define(_mod, "mill", Station(job =>
        {
            calls.Add(job);
            return pending.Task;  // e.g. ItemCosts.Take(selection, 2, job.Id): settles after the next step
        }));
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        var first = Assert.Single(calls);
        var saved = Assert.Single(_book.Jobs);  // what the world's save holds now
        Assert.Equal((first.Id, Mod, "mill", 1u, 0), (saved.Id, saved.Mod, saved.Station, saved.NpcId, saved.Spot));
        Step(5);
        Assert.Single(calls);  // under way: not called again

        // the process ends there; a new one loads that save, its mod defines the station again
        RoutineTravelDriver.Forget();
        Fakes();
        var restored = System.Text.Json.JsonSerializer.Deserialize<RoutineBook>(System.Text.Json.JsonSerializer.Serialize(_book))!;
        restored.Jobs.Add(restored.Jobs[0]);  // duplicate row in a save
        RoutineTravelDriver.Book = () => restored;
        RoutineTravelDriver.Restored(restored);
        Assert.Single(calls);  // no station yet: it waits for its definition
        var replay = new List<RoutineJob>();
        RoutineTravelDriver.Define(_mod, "mill", Station(job =>
        {
            replay.Add(job);
            return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
        }));
        var again = Assert.Single(replay);
        Assert.Equal((first.Id, true, 0ul), (again.Id, again.Replay, again.Invocation));
        RoutineTravelDriver.Clock = () => null;  // a finished replay needs no new minutes to settle
        Step();
        Assert.Empty(restored.Jobs);
        Assert.Empty(_settles);  // the task it settled was the earlier session's
        RoutineTravelDriver.Define(_mod, "mill", Station(job =>
        {
            replay.Add(job);
            return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
        }));
        Assert.Single(replay);  // once
    }

    [Fact]
    public void A_saved_job_waits_for_a_mod_that_is_not_there_and_older_books_have_none()
    {
        // the effect began (its ingredients may be gone) and its mod is missing at this start: the job is not lost
        var id = Guid.NewGuid();
        _book.Jobs.Add(new SavedJob { Id = id, Mod = Mod, Station = "mill", NpcId = 1 });
        _book.Jobs.Add(new SavedJob { Id = Guid.NewGuid(), Mod = "", Station = "mill", NpcId = 2 });  // no job at all
        RoutineTravelDriver.Restored(_book);
        Step();
        Assert.Equal(id, Assert.Single(_book.Jobs).Id);

        // a later start has the mod: its job is done under the same id, once
        var later = System.Text.Json.JsonSerializer.Deserialize<RoutineBook>(System.Text.Json.JsonSerializer.Serialize(_book))!;
        RoutineTravelDriver.Forget();
        Fakes();
        RoutineTravelDriver.Book = () => later;
        RoutineTravelDriver.Restored(later);
        var replay = new List<RoutineJob>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Work = job => { replay.Add(job); return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done); },
        });
        Step();
        Step();
        var again = Assert.Single(replay);
        Assert.Equal((id, true), (again.Id, again.Replay));
        Assert.Empty(later.Jobs);

        var older = System.Text.Json.JsonSerializer.Deserialize<RoutineBook>("""{"Format":1,"World":"w","LastRevision":3,"Assignments":[],"RemovedByOwner":[]}""")!;
        Assert.Empty(older.Jobs);
    }

    [Fact]
    public void The_window_end_frees_the_spot_for_the_one_who_waited_first_and_takes_his_place_away()
    {
        // villager 1's job window is 600-900; 2 and 3 work all day; one spot
        var block = new RoutineBlock
        {
            Version = 1,
            Windows = [new RoutineWindow(600, 900, Mill)],
            Fallback = new IdleTask(),
        };
        var plan = Assign(block, 1);
        var allDay = RoutineCompiler.Plan("routine all", Mod, "all", Mills());
        RoutineRegistry.Add(new RoutineDefinition(Mod, "all", RoutineIdentity.Guid(Mod, "all"), allDay, Mills()));
        _book.Record(3, Mod, allDay, false, 3);
        _book.Record(2, Mod, allDay, false, 2);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation { Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done) });
        _minute = 700;
        Step();
        Assert.Equal([(1u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), (2u, "mill", null, RoutineNative.WhyStationBusy),
            (3u, "mill", null, RoutineNative.WhyStationBusy)], _places.OrderBy(p => p.Npc));
        _places.Clear();
        _minute = 900;
        Step();
        // 1's window ended: his place goes; 2 and 3 waited from the same step, so the lower id first
        Assert.Contains((1u, "mill", (WorldPosition?)null, RoutineNative.WhyNone), _places);
        Assert.Contains((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places);
        Assert.DoesNotContain(_places, p => p.Npc == 3);
        _ = plan;
    }

    [Fact]
    public void A_manual_suspension_gives_his_spot_to_those_at_work()
    {
        var plan = Assign(Mills(), 1, 2);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation { Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done) });
        Step();
        _places.Clear();
        _book.Record(1, Mod, plan, manualSuspended: true, revision: 10);
        Step();
        Assert.Equal([(1u, "mill", (WorldPosition?)null, RoutineNative.WhyNone), (2u, "mill", SpotA, RoutineNative.WhyNone)], _places);
    }

    [Fact]
    public void A_station_waits_for_the_minute_before_its_window_and_not_for_other_mods_plans()
    {
        Assign(Mills(600, 900, allDay: false), 1);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation { Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done) });
        _minute = 598.5;
        Step();
        Assert.Empty(_places);
        Step(0.6);  // 599.1: the window begins within the minute
        Assert.Single(_places);
        var other = new ModContext(new ModInfo("other", "Other", "1.0.0", Path.GetTempPath()), new Logger(8), Path.GetTempPath()) { Owner = 8 };
        Assert.True(RoutineTravelDriver.Undefine(Mod, "mill"));
        RoutineTravelDriver.Define(other, "mill", new RoutineStation { Spots = [SpotA], Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done) });
        _places.Clear();
        Step();
        Assert.Empty(_places);  // routine-test's plan names its own mill, not other's
    }

    [Fact]
    public void Work_runs_as_its_mod_and_a_reentrant_removal_does_not_restore_the_spot()
    {
        Assign(Mills(), 1);
        ModContext? caller = null;
        var effects = 0;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ =>
            {
                ++effects;
                caller = ModContext.CurrentMod;
                RoutineTravelDriver.Undefine(Mod, "mill");
                return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        Step();
        Assert.Same(_mod, caller);
        Assert.Equal(1, effects);
        Assert.Null(_places.Last().At);
        Assert.Empty(_book.Jobs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stock_and_room_are_checked_again_before_work(bool missingItem)
    {
        Assign(Mills(), 1);
        _stock[(Chest, Log)] = 2;
        _free[Shelf] = 2;
        var effects = 0;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Needs = [new(Chest, Log, 1), new(Chest, Log, 1)], Room = [new(Shelf, 2)],
            Work = _ => { effects++; return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done); },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        if (missingItem) _stock[(Chest, Log)]--; else _free[Shelf]--;
        Step(30);
        Assert.Equal(0, effects);
        Assert.Equal(missingItem ? RoutineNative.WhyNoIngredients : RoutineNative.WhyNoOutputSpace, _places.Last().Why);
    }

    [Fact]
    public void A_duplicate_working_event_after_settle_cannot_begin_another_effect()
    {
        Assign(Mills(), 1);
        var calls = 0;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => { calls++; return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done); },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        var e = Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(e);
        Step(30);
        RoutineTravelDriver.Observe(e);
        Step(30);
        Assert.Equal(1, calls);
        Assert.Single(_settles);
    }

    [Fact]
    public void A_foreign_world_cannot_replay_the_saved_jobs()
    {
        _book.World = "elsewhere";
        _book.Jobs.Add(new SavedJob { Id = Guid.NewGuid(), Mod = Mod, Station = "mill", NpcId = 1 });
        RoutineStore.Restore(_book, "here", _ => true, _ => null);
        Assert.Empty(_book.Jobs);
    }

    [Fact]
    public void Changing_world_drops_old_callbacks_and_allows_replay_in_the_restored_world()
    {
        Assign(Mills(), 1);
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation { Spots = [SpotA], Work = _ => pending.Task });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        var job = Assert.Single(_book.Jobs);
        RoutineTravelDriver.Session = () => 2;
        RoutineTravelDriver.Restored(_book);
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        Assert.Single(_book.Jobs);
        Assert.Empty(_settles);
        var replay = new List<RoutineJob>();
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA],
            Work = j => { replay.Add(j); return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done); },
        });
        Step();
        Assert.Equal(job.Id, Assert.Single(replay).Id);
        Assert.Empty(_book.Jobs);
    }

    [Fact]
    public void A_detached_effect_holds_its_seat_across_redefinition_until_it_completes()
    {
        Assign(Mills(), 1, 2);
        var pending = new TaskCompletionSource<RoutineJobOutcome>();
        var station = new RoutineStation { Spots = [SpotA], Work = _ => pending.Task };
        RoutineTravelDriver.Define(_mod, "mill", station);
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Step(30);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Working, RoutineTaskState.Suspended));
        _book.Find(1)!.ManualSuspended = true;
        RoutineTravelDriver.Define(_mod, "mill", station);
        _places.Clear();
        Step();
        Assert.Contains((2u, "mill", (WorldPosition?)null, RoutineNative.WhyStationBusy), _places);
        Assert.DoesNotContain(_places, x => x.At != null);
        pending.SetResult(RoutineJobOutcome.Done);
        Step();
        Assert.Empty(_book.Jobs);
        Assert.Contains((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places);
    }

    [Fact]
    public void The_next_waiter_takes_the_seat_on_unload_and_slot_reuse_does_not_retarget()
    {
        Assign(Mills(), 1, 2);
        _stock[(Chest, Log)] = 2;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Needs = [new(Chest, Log, 2)],
            Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        Step();
        RoutineTravelDriver.VillagerOf = npc => npc == 1 ? null : new Villager(new EntityId(1234), npc);
        Step();
        Assert.Equal((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places.Last());
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 2u);
        Step();
        Assert.Equal(RoutineNative.WhyNoIngredients, _places.Last().Why);
    }

    [Fact]
    public void Manual_settle_prevents_work_even_before_the_next_native_pre()
    {
        Assign(Mills(), 1);
        var count = 0;
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Work = _ => { count++; return System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done); },
        });
        Step();
        _tasks[1] = (11, RoutineTaskState.Working);
        RoutineTravelDriver.Observe(Task(1, 11, Mill, RoutineTaskState.Started, RoutineTaskState.Working));
        Assert.Equal(RoutineNative.Ok, RoutineTravelDriver.SettleNative(7, 1, 11, RoutineJobOutcome.Failed));
        Step(30);
        Assert.Equal(0, count);
        Assert.Single(_settles);
    }

    // ---- places that follow --------------------------------------------------------------------------------------------

    [Fact]
    public void A_nearby_worker_tracks_small_target_changes_and_cannot_follow_a_recycled_entity()
    {
        Assign(Travel, 1);
        var target = new EntityId(77);
        var npc = new Villager(new EntityId(1001), 1);
        _entities[npc.Entity] = new WorldPosition(2.1, 0, 0);
        _entities[target] = new WorldPosition(5, 0, 0);
        RoutineTravelDriver.Follow(_mod, npc, "market", target);
        _entities[target] = new WorldPosition(5.5, 0, 0);
        Step();
        Assert.Equal((WorldPosition?)_entities[target], _places.Last().At);
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 2u);
        Step();
        Assert.Equal(RoutineNative.WhyTargetGone, _places.Last().Why);
        Assert.Null(_places.Last().At);
    }

    // 1.0 review (v1-entityref-alive R1): an entity the save loaded is captured with kiln.world's incarnation as its EntityRef
    // serial and as the ECS generation. When kiln.world has no answer for EntityRef.Of at one capture (its ledger busy through
    // every try), that ref has no serial: with the same session and generation it is still the same entity (before, a
    // follower was told TargetGone, and a station defined in such a moment never had its ingredients again). Another
    // generation is another entity, as before.
    private const ulong Incarnation41 = 0x4000_0007_0000_0029;

    [Fact]
    public void A_follower_keeps_a_loaded_target_whose_ref_had_no_serial_for_a_moment()
    {
        Assign(Travel, 1);
        var target = new EntityId(77);
        var npc = new Villager(new EntityId(1001), 1);
        _entities[npc.Entity] = new WorldPosition(2.1, 0, 0);
        _entities[target] = new WorldPosition(5, 0, 0);
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, Incarnation41), 1ul, 41u);
        RoutineTravelDriver.Follow(_mod, npc, "market", target);
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 41u);
        _entities[target] = new WorldPosition(5.5, 0, 0);
        Step();
        Assert.Equal((WorldPosition?)_entities[target], _places.Last().At);
        Assert.Equal(RoutineNative.WhyNone, _places.Last().Why);
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 42u);
        Step();
        Assert.Equal(RoutineNative.WhyTargetGone, _places.Last().Why);
    }

    [Fact]
    public void A_station_defined_while_its_chests_ref_had_no_serial_still_finds_its_ingredients()
    {
        Assign(Mills(), 1, 2);
        _stock[(Chest, Log)] = 2;
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, 0), 1ul, 41u);
        RoutineTravelDriver.Define(_mod, "mill", new RoutineStation
        {
            Spots = [SpotA], Needs = [new(Chest, Log, 2)],
            Work = _ => System.Threading.Tasks.Task.FromResult(RoutineJobOutcome.Done),
        });
        RoutineTravelDriver.Capture = (_, e) => (new EntityRef(e, Incarnation41), 1ul, 41u);
        Step();
        RoutineTravelDriver.VillagerOf = npc => npc == 1 ? null : new Villager(new EntityId(1234), npc);
        Step();
        Assert.Equal((2u, "mill", (WorldPosition?)SpotA, RoutineNative.WhyNone), _places.Last());
    }

    [Fact]
    public void A_followed_place_moves_past_half_the_smallest_radius_and_says_TargetGone_while_away()
    {
        Assign(Travel, 1);  // the goTo's radius is 3 m: the place moves after 1.5 m
        var target = new EntityId(77);
        var npc = new Villager(new EntityId(1001), 1);
        _entities[npc.Entity] = new WorldPosition(100, 0, 0);
        _entities[target] = new WorldPosition(5, 0, 0);
        RoutineTravelDriver.Follow(_mod, npc, "market", target);
        Assert.Equal([(1u, "market", (WorldPosition?)new WorldPosition(5, 0, 0), RoutineNative.WhyNone)], _places);
        _entities[target] = new WorldPosition(6.4, 0, 0);
        Step();
        Assert.Single(_places);
        _entities[target] = new WorldPosition(6.6, 0, 0);
        Step();
        Assert.Equal((WorldPosition?)new WorldPosition(6.6, 0, 0), _places[^1].At);
        _entities.Remove(target);
        Step();
        Step();
        Assert.Equal(3, _places.Count);
        Assert.Equal((1u, "market", (WorldPosition?)null, RoutineNative.WhyTargetGone), _places[^1]);
        _entities[target] = new WorldPosition(7, 0, 0);
        Step();
        Assert.Equal((WorldPosition?)new WorldPosition(7, 0, 0), _places[^1].At);
        RoutineTravelDriver.Unfollow(Mod, 1, "market");
        _entities[target] = new WorldPosition(70, 0, 0);
        Step();
        Assert.Equal(4, _places.Count);
    }

    // ---- the leash -----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_leash_reaches_a_far_place_while_its_window_is_current()
    {
        Assign(Travel, 1);
        var npc = new Villager(new EntityId(1001), 1);
        RoutineTravelDriver.Placed(_mod, npc, "market", new WorldPosition(50, 0, 0));
        _minute = 400;  // the goTo window
        Step();
        Assert.Equal([(1u, 53.0)], _leash.Widens);  // 50 m from home and the window's 3 m
        Step();
        Assert.Single(_leash.Widens);
        RoutineTravelDriver.Placed(_mod, npc, "market", new WorldPosition(10, 0, 0));  // within his 20 m
        Step();
        Assert.Equal([1u], _leash.Narrows);
        RoutineTravelDriver.Placed(_mod, npc, "market", new WorldPosition(50, 0, 0));
        Step();
        Assert.Equal(2, _leash.Widens.Count);
        _minute = 1100;  // no travel window
        Step();
        Assert.Equal([1u, 1u], _leash.Narrows);
    }
}
