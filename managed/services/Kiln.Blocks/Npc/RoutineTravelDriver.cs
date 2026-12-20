// SPDX-License-Identifier: MIT
// The managed side of routine travel and jobs (since 1.0), one pass per step on the tick thread, server side only:
// - places that follow an entity (Routines.SetPlace with an EntityId): moved when the target moved more than half the
//   smallest radius of the windows that name the place, TargetGone while it is not in the world;
// - stations (Routines.DefineStation): a spot per worker while one of his job windows is current (or begins within the
//   minute), each job's stock and room reserved against the other jobs', the spot sent as his place or the reason he waits;
// - the work: the game minutes a job is Working (kiln.routines' word, from its task events), the effect once its time is
//   over and kiln.routines still has him Working under that invocation, and the settle with the effect's outcome;
// - the effect across a restart: a job whose effect began is in the world's routine book until it ends, and is called
//   again with the same id when its station is defined in a later session (ItemCosts' request ids make that one take);
// - the game's leash (GameVillagers' private ActiveNpcState layer, under an owner of its own): widened while a travel
//   window is current and its place lies farther from home than the leash reaches, narrowed after.
// Nothing here completes or refuses a task by itself: kiln.routines judges the arrival, and a job ends only by its settle.
namespace Kiln;

internal static unsafe class RoutineTravelDriver
{
    // ---- what the driver reads and calls (tests set them) ---------------------------------------------------------------

    /// <summary>KILN_ROUTINES_TRAVEL_* bits served now.</summary>
    internal static Func<uint> Flags = () => RoutineNative.Travel(RoutineNative.T);
    /// <summary>set_place: (owner, villager, name, point or null, why); a null point with why 0 takes the place away.</summary>
    internal static Func<ulong, uint, string, WorldPosition?, uint, int> Place = NativePlace;
    /// <summary>settle_job: (owner, villager, invocation, why).</summary>
    internal static Func<ulong, uint, ulong, uint, int> Settle = NativeSettle;
    /// <summary>The minute of the game day (fractional) and the clock's change counter; null when unknown.</summary>
    internal static Func<(double Minute, uint Counter)?> Clock = GameClock;
    /// <summary>The villager's current task as kiln.routines has it: its invocation and state; null when it has none.</summary>
    internal static Func<uint, (ulong Invocation, RoutineTaskState State)?> TaskOf = NativeTask;
    internal static Func<EntityId, WorldPosition?> PositionOf = e => World.TryGetPosition(e, out var p) ? p : null;
    /// <summary>How many of an item an inventory holds, and how many of its slots of a category are empty; null unreadable.</summary>
    internal static Func<EntityId, ItemId, int?> StockOf = (e, item) => Inventory(e)?.Count(item);
    internal static Func<EntityId, InventoryCategory, int?> FreeOf = (e, category) => Inventory(e)?.FreeSlots(category);
    /// <summary>The world's routine book (assignments and jobs whose effect began); null while the world's data is not there.</summary>
    internal static Func<RoutineBook?> Book = RoutineSaves.CurrentBook;
    internal static Func<long> Session = () => Lifecycle.ServerSession;
    internal static Func<string, bool> OwnerLoaded = Mods.IsLoaded;
    internal static IRoutineLeash Leash = new GameLeash();
    internal static Func<uint, Villager?> VillagerOf = FindVillager;
    internal static Action<LogLevel, string> Log = BlocksBridge.Log;

    // ---- state --------------------------------------------------------------------------------------------------------

    private sealed class Station(ModContext mod, string name, RoutineStation def)
    {
        public readonly ModContext Mod = mod;
        public readonly string Name = name;
        public readonly RoutineStation Def = def;
        public readonly uint[] Seats = new uint[def.Spots.Count];
    }

    // one job's stock and room, reserved
    private sealed class Hold(RoutineStation def)
    {
        public readonly RoutineStation Def = def;
    }

    private sealed class Worker(uint npcId, Station station, int spot)
    {
        public readonly uint NpcId = npcId;
        public readonly Station Station = station;
        public readonly int Spot = spot;
        public Hold? Hold;  // for his next job, or the one at work
        public Job? Job;
        public uint Sent = NotSent;  // what his place says: WhyNone (the spot) or why he waits
    }

    private sealed class Job(Guid id, Station station, uint npcId, int spot, ulong invocation, int minutes, Hold hold)
    {
        public readonly Guid Id = id;
        public readonly Station Station = station;
        public readonly uint NpcId = npcId;
        public readonly int Spot = spot;
        public readonly ulong Invocation = invocation;
        public readonly int Minutes = minutes;
        public readonly Hold Hold = hold;
        public double Worked;
        public Task<RoutineJobOutcome>? Effect;
    }

    private sealed class Follower(ModContext mod, Villager npc, string name, EntityId target)
    {
        public readonly ModContext Mod = mod;
        public readonly Villager Npc = npc;
        public readonly string Name = name;
        public readonly EntityId Target = target;
        public WorldPosition? Sent;  // null: TargetGone (or nothing yet)
        public bool Told;
    }

    private const uint NotSent = uint.MaxValue;

    private static readonly Dictionary<(string Mod, string Name), Station> Stations = new();
    private static readonly Dictionary<uint, Worker> Workers = new();
    private static readonly List<Hold> Holds = [];
    private static readonly List<Job> Effects = [];  // effects under way that no worker holds (released, or a replay)
    private static readonly HashSet<Guid> Live = [];  // jobs of this session whose effect began
    private static readonly Dictionary<uint, long> Since = new();  // when each villager began to want his station
    private static readonly Dictionary<(string Mod, uint Npc, string Name), ulong> Waiting = new();  // StationBusy sent, by owner
    private static readonly Dictionary<(string Mod, uint Npc, string Name), Follower> Follows = new();
    private static readonly Dictionary<(string Mod, uint Npc, string Name), WorldPosition> Points = new();  // SetPlace's
    private static readonly Dictionary<uint, Villager> Known = new();
    private static readonly Dictionary<uint, (double Leash, double Need)> Widened = new();
    private static readonly HashSet<ModContext> Watched = [];
    private static readonly Dictionary<EntityId, InventoryContents?> Read = new();
    private static (double Minute, uint Counter)? _clock;
    private static long _since, _session = -1;
    private static uint _rows = NotSent;
    private static IDisposable? _tick;
    private static bool _toldLeash;

    // ---- calls of Routines -----------------------------------------------------------------------------------------------

    // FLT_EPSILON (C's, not float.Epsilon): the distance from 1 to the next float
    private static readonly float FltEpsilon = MathF.BitIncrement(1f) - 1f;

    /// <summary>A point kiln.routines takes: finite as a float, and not within FLT_EPSILON of (0, 0, 0) on every axis, which
    /// the game's walk reads as no point (S 0x47680; set_place refuses it the same way).</summary>
    public static bool Walkable(WorldPosition p)
    {
        float x = (float)p.X, y = (float)p.Y, z = (float)p.Z;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return false;
        return !(MathF.Abs(x) <= FltEpsilon && MathF.Abs(y) <= FltEpsilon && MathF.Abs(z) <= FltEpsilon);
    }

    public static int Send(ulong owner, uint npcId, string name, WorldPosition? at) => Place(owner, npcId, name, at, RoutineNative.WhyNone);

    /// <summary>A place SetPlace or ClearPlace set: kept for the leash.</summary>
    public static void Placed(ModContext mod, Villager npc, string name, WorldPosition? at)
    {
        Known[npc.NpcId] = npc;
        Watch(mod);
        if (at is { } p) Points[(mod.Info.Id, npc.NpcId, name)] = p;
        else Points.Remove((mod.Info.Id, npc.NpcId, name));
    }

    public static void Follow(ModContext mod, Villager npc, string name, EntityId target)
    {
        var key = (mod.Info.Id, npc.NpcId, name);
        Points.Remove(key);
        Known[npc.NpcId] = npc;
        Watch(mod);
        var f = Follows[key] = new Follower(mod, npc, name, target);
        Track(f, Plans(Book()));
    }

    public static void Unfollow(string mod, uint npcId, string name) => Follows.Remove((mod, npcId, name));

    public static int SettleNative(ulong owner, uint npcId, ulong invocation, RoutineJobOutcome outcome) =>
        Settle(owner, npcId, invocation, Why(outcome));

    public static void Define(ModContext mod, string name, RoutineStation def)
    {
        Watch(mod);
        Undefine(mod.Info.Id, name, keepPlaces: true);
        Stations[(mod.Info.Id, name)] = new Station(mod, name, def);
        // a job of this station whose effect began in an earlier session (or before the mod's reload) and did not end
        if (Book() is { } book) Replay(book, mod.Info.Id, name);
    }

    public static bool Undefine(string mod, string name) => Undefine(mod, name, keepPlaces: false);

    private static bool Undefine(string mod, string name, bool keepPlaces)
    {
        if (!Stations.Remove((mod, name), out var s)) return false;
        foreach (var w in Workers.Values.Where(w => w.Station == s).ToList()) Release(w, clearPlace: !keepPlaces);
        return true;
    }

    // ---- the step ---------------------------------------------------------------------------------------------------------

    /// <summary>Kiln.Blocks' data tick: from then on the driver runs every step (its own service tick).</summary>
    public static void Tick() => _tick ??= BlocksBridge.AddTick("kiln blocks routine travel", _ => Step());

    public static void Step()
    {
        ReportRows();
        if (!(Client.IsDedicatedServer || Client.IsHosting) && !Testing) return;
        var session = Session();
        if (session != _session)
        {
            if (_session != -1) WorldGone();
            _session = session;
        }
        if (Flags() == 0) return;
        Read.Clear();
        var plans = Plans(Book());
        var clock = Clock();
        double passed = 0;
        if (clock is { } c && _clock is { } last && last.Counter == c.Counter)
        {
            passed = c.Minute - last.Minute;
            if (passed < 0) passed += RoutinePlan.MinutesPerDay;  // past midnight
        }
        _clock = clock;
        foreach (var f in Follows.Values.ToList()) Track(f, plans);
        if (clock is { } now) Seat(plans, (int)Math.Floor(now.Minute) % RoutinePlan.MinutesPerDay);
        Work(passed);
        Reach(plans, clock is { } at ? (int)Math.Floor(at.Minute) % RoutinePlan.MinutesPerDay : -1);
    }

    /// <summary>Set by tests that run without a server world.</summary>
    internal static bool Testing;

    // The plans of the villagers whose routine is bound now (the book's rows whose plan is defined with the saved hash).
    private static Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> Plans(RoutineBook? book)
    {
        var r = new Dictionary<uint, (SavedRoutine, RoutinePlan)>();
        if (book == null) return r;
        foreach (var row in book.Assignments)
            if (RoutineRegistry.Find(row.Key)?.Plan is { } plan && plan.ContentHash == row.ContentHash)
                r[row.NpcId] = (row, plan);
        return r;
    }

    // A follower's place: TargetGone while the target is not there; else its point when it moved past the threshold.
    private static void Track(Follower f, Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans)
    {
        var owner = f.Mod.Owner;
        if (PositionOf(f.Target) is not { } p || !Walkable(p))
        {
            if (f.Sent == null && f.Told) return;
            if (Place(owner, f.Npc.NpcId, f.Name, null, RoutineNative.WhyTargetGone) == RoutineNative.Ok) (f.Sent, f.Told) = (null, true);
            return;
        }
        if (f.Sent is { } sent && sent.DistanceTo(p) <= HalfRadius(plans, f)) return;
        if (Place(owner, f.Npc.NpcId, f.Name, p, RoutineNative.WhyNone) == RoutineNative.Ok) (f.Sent, f.Told) = (p, true);
    }

    // Half the smallest radius of the windows of the villager's plan (the follower's mod's) that name the place; none: never.
    private static double HalfRadius(Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans, Follower f)
    {
        if (!plans.TryGetValue(f.Npc.NpcId, out var a) || RoutineIdentity.ModOf(a.Row.Key) != f.Mod.Info.Id) return double.PositiveInfinity;
        var half = double.PositiveInfinity;
        foreach (var w in a.Plan.Windows)
            if (RoutineKinds.Travels(w.Task) && w.Place == f.Name) half = Math.Min(half, w.RadiusMm / 2000.0);
        return half;
    }

    // The station a plan's window at `minute` names, of the plan's mod; null when it is no job window or no station.
    private static Station? StationAt(RoutinePlan plan, string mod, int minute)
    {
        var i = plan.Select(minute);
        if (i < 0) return null;
        var w = plan.Windows[i];
        return w.Task == RoutineKind.Job && Stations.TryGetValue((mod, w.Place), out var s) ? s : null;
    }

    private static void Seat(Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans, int minute)
    {
        var want = new Dictionary<uint, Station>();
        if (Stations.Count > 0)
            foreach (var (npc, (row, plan)) in plans)
            {
                if (row.ManualSuspended) continue;  // a manual command holds him: his spot goes to those at work
                var mod = RoutineIdentity.ModOf(row.Key);
                if ((StationAt(plan, mod, minute) ?? StationAt(plan, mod, (minute + 1) % RoutinePlan.MinutesPerDay)) is { } s) want[npc] = s;
            }
        foreach (var w in Workers.Values.ToList())
            if (!want.TryGetValue(w.NpcId, out var s) || s != w.Station) Release(w, clearPlace: true);
        foreach (var npc in Since.Keys.ToList())
            if (!want.ContainsKey(npc)) Since.Remove(npc);
        // one who waited and no longer wants that station: his place goes
        foreach (var ((mod, npc, name), owner) in Waiting.ToList())
            if (!want.TryGetValue(npc, out var s) || s.Mod.Info.Id != mod || s.Name != name)
            {
                Waiting.Remove((mod, npc, name));
                Place(owner, npc, name, null, RoutineNative.WhyNone);
            }
        foreach (var (npc, s) in want.OrderBy(x => Since.TryGetValue(x.Key, out var t) ? t : long.MaxValue).ThenBy(x => x.Key))
        {
            if (!Since.ContainsKey(npc)) Since[npc] = ++_since;
            if (!Workers.TryGetValue(npc, out var w))
            {
                var spot = Array.IndexOf(s.Seats, 0u);
                if (spot < 0)
                {
                    SendBusy(s, npc);
                    continue;
                }
                s.Seats[spot] = npc;
                Workers[npc] = w = new Worker(npc, s, spot);
                if (Waiting.Remove((s.Mod.Info.Id, npc, s.Name))) w.Sent = RoutineNative.WhyStationBusy;
            }
            if (w.Hold == null && w.Job == null) Ready(w);
        }
    }

    // A villager who waits for a spot: his place says StationBusy (no worker holds it for him).
    private static void SendBusy(Station s, uint npc)
    {
        var key = (s.Mod.Info.Id, npc, s.Name);
        if (Waiting.ContainsKey(key)) return;
        if (Place(s.Mod.Owner, npc, s.Name, null, RoutineNative.WhyStationBusy) == RoutineNative.Ok) Waiting[key] = s.Mod.Owner;
    }

    // Reserves the next job's stock and room: the spot becomes his place, or his place says why he waits.
    private static void Ready(Worker w)
    {
        var why = Reserve(w.Station.Def);
        if (why == RoutineNative.WhyNone) Holds.Add(w.Hold = new Hold(w.Station.Def));
        if (w.Sent == why) return;
        var spot = w.Station.Def.Spots[w.Spot];
        if (Place(w.Station.Mod.Owner, w.NpcId, w.Station.Name, why == RoutineNative.WhyNone ? spot : null, why) == RoutineNative.Ok) w.Sent = why;
    }

    private static uint Reserve(RoutineStation def)
    {
        foreach (var (inventory, item) in def.Needs.Select(n => (n.Inventory, n.Item)).Distinct())
        {
            var need = def.Needs.Where(n => n.Inventory == inventory && n.Item == item).Sum(n => (long)n.Count);
            var held = Holds.SelectMany(h => h.Def.Needs).Where(n => n.Inventory == inventory && n.Item == item).Sum(n => (long)n.Count);
            if ((StockOf(inventory, item) ?? 0) - held < need) return RoutineNative.WhyNoIngredients;
        }
        foreach (var (inventory, category) in def.Room.Select(r => (r.Inventory, r.Category)).Distinct())
        {
            var need = def.Room.Where(r => r.Inventory == inventory && r.Category == category).Sum(r => (long)r.Slots);
            var held = Holds.SelectMany(h => h.Def.Room).Where(r => r.Inventory == inventory && r.Category == category).Sum(r => (long)r.Slots);
            if ((FreeOf(inventory, category) ?? 0) - held < need) return RoutineNative.WhyNoOutputSpace;
        }
        return RoutineNative.WhyNone;
    }

    // He leaves the station: his spot frees, a job at work ends without its effect (one whose effect began finishes on its
    // own), his reservation goes.
    private static void Release(Worker w, bool clearPlace)
    {
        Workers.Remove(w.NpcId);
        if (w.Station.Seats[w.Spot] == w.NpcId) w.Station.Seats[w.Spot] = 0;
        if (w.Job is { Effect: not null } j) Effects.Add(j);  // its hold goes when the effect ends
        else if (w.Hold != null) Holds.Remove(w.Hold);
        if (clearPlace && w.Sent != NotSent) Place(w.Station.Mod.Owner, w.NpcId, w.Station.Name, null, RoutineNative.WhyNone);
    }

    // ---- the work ---------------------------------------------------------------------------------------------------------

    /// <summary>A task event (tick thread): a job of a station starts its work time when kiln.routines has him Working, and
    /// ends without its effect when he stops before the effect began.</summary>
    public static void Observe(RoutineTaskChangedEvent e)
    {
        if (e.Teardown)
        {
            WorldGone();
            return;
        }
        if (!Workers.TryGetValue(e.NpcId, out var w) || e.Task is not JobTask task || task.Station != w.Station.Name ||
            RoutineIdentity.ModOf(e.Key) != w.Station.Mod.Info.Id)
            return;
        if (e.To == RoutineTaskState.Working)
        {
            if (w.Job is { } job)
            {
                if (job.Invocation == e.Invocation) return;  // the same job seen again: it goes on
                // another job began while one was held (its stop was not seen): one whose effect began keeps its hold
                if (job.Effect != null)
                {
                    Effects.Add(job);
                    w.Hold = null;
                }
                w.Job = null;
            }
            if (w.Hold == null)
            {
                Ready(w);  // nothing reserved yet: now, or his place says why and kiln.routines stops him
                if (w.Hold == null) return;
            }
            w.Job = new Job(Guid.NewGuid(), w.Station, w.NpcId, w.Spot, e.Invocation, task.Minutes, w.Hold);
        }
        else if (e.From == RoutineTaskState.Working && w.Job is { Effect: null } stopped && stopped.Invocation == e.Invocation)
            w.Job = null;  // no effect; the reservation stays his for the next job
    }

    private static void Work(double passed)
    {
        foreach (var w in Workers.Values.ToList())
        {
            if (w.Job is not { } j) continue;
            if (j.Effect == null)
            {
                j.Worked += passed;
                if (j.Worked < j.Minutes) continue;
                // the effect only for a job kiln.routines has at work now: a stop whose event was lost ends it here
                if (TaskOf(w.NpcId) is not { State: RoutineTaskState.Working } now || now.Invocation != j.Invocation)
                {
                    w.Job = null;
                    continue;
                }
                Begin(j, replay: false);
            }
            if (j.Effect!.IsCompleted) Finish(j, w);
        }
        foreach (var j in Effects.ToList())
            if (j.Effect!.IsCompleted)
            {
                Effects.Remove(j);
                Finish(j, null);
            }
    }

    private static void Begin(Job j, bool replay)
    {
        Live.Add(j.Id);
        if (!replay && Book() is { } book)
            book.Jobs.Add(new SavedJob { Id = j.Id, Mod = j.Station.Mod.Info.Id, Station = j.Station.Name, NpcId = j.NpcId, Spot = j.Spot });
        var job = new RoutineJob(j.Id, j.NpcId, j.Station.Name, j.Spot, j.Invocation, replay);
        try
        {
            j.Effect = j.Station.Def.Work(job) ?? Task.FromResult(RoutineJobOutcome.Failed);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"routines: {j.Station.Mod.Info.Id}: the job {j.Id} at station {j.Station.Name} threw: {e.Message}");
            j.Effect = Task.FromResult(RoutineJobOutcome.Failed);
        }
    }

    private static void Finish(Job j, Worker? w)
    {
        RoutineJobOutcome outcome;
        if (j.Effect!.IsCompletedSuccessfully) outcome = j.Effect.Result;
        else
        {
            outcome = RoutineJobOutcome.Failed;
            Log(LogLevel.Warn, $"routines: {j.Station.Mod.Info.Id}: the job {j.Id} at station {j.Station.Name} failed: {j.Effect.Exception?.GetBaseException().Message ?? "canceled"}");
        }
        // one result per job: kiln.routines takes it while he is still at work under that invocation (a replay's task was
        // the earlier session's)
        if (j.Invocation != 0) Settle(j.Station.Mod.Owner, j.NpcId, j.Invocation, Why(outcome));
        Live.Remove(j.Id);
        if (Book() is { } book) book.Jobs.RemoveAll(s => s.Id == j.Id);
        Holds.Remove(j.Hold);
        if (w == null || w.Job != j) return;
        w.Job = null;
        w.Hold = null;
        Ready(w);  // the next job: at once, so his place says why before kiln.routines starts it
    }

    private static uint Why(RoutineJobOutcome outcome) => outcome switch
    {
        RoutineJobOutcome.Done => RoutineNative.WhyNone,
        RoutineJobOutcome.NoIngredients => RoutineNative.WhyNoIngredients,
        RoutineJobOutcome.NoOutputSpace => RoutineNative.WhyNoOutputSpace,
        _ => RoutineNative.WhyJobFailed,
    };

    /// <summary>The world's book was restored (a world start): jobs of mods that are not loaded go; the others are replayed
    /// when their station is defined (now, or when the mod defines it).</summary>
    public static void Restored(RoutineBook book)
    {
        book.Jobs.RemoveAll(j => !OwnerLoaded(j.Mod));
        foreach (var (mod, name) in book.Jobs.Select(j => (j.Mod, j.Station)).Distinct().ToList()) Replay(book, mod, name);
    }

    private static void Replay(RoutineBook book, string mod, string name)
    {
        if (!Stations.TryGetValue((mod, name), out var s)) return;
        foreach (var saved in book.Jobs.Where(j => j.Mod == mod && j.Station == name && !Live.Contains(j.Id)).ToList())
        {
            var hold = new Hold(s.Def);
            Holds.Add(hold);
            var j = new Job(saved.Id, s, saved.NpcId, saved.Spot, 0, 0, hold);
            Begin(j, replay: true);
            Effects.Add(j);
        }
    }

    // ---- the leash ----------------------------------------------------------------------------------------------------------

    // While a travel window is current and its place lies farther from home than his leash reaches (with the window's
    // radius), the leash is widened to reach it; narrowed when no window needs it.
    private static void Reach(Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans, int minute)
    {
        var need = new Dictionary<uint, double>();
        if (minute >= 0)
            foreach (var (npc, (row, plan)) in plans)
            {
                var i = plan.Select(minute);
                if (i < 0 || row.ManualSuspended || !RoutineKinds.Travels(plan.Windows[i].Task)) continue;
                var w = plan.Windows[i];
                if (PlaceOf(RoutineIdentity.ModOf(row.Key), npc, w) is not { } at) continue;
                if (VillagerOf(npc) is not { } v || Leash.Home(v) is not { } home) continue;
                need[npc] = home.DistanceTo(at) + w.RadiusMm / 1000.0;
            }
        foreach (var (npc, (leash, _)) in Widened.ToList())
            if (!need.TryGetValue(npc, out var d) || d <= leash)
            {
                if (VillagerOf(npc) is { } v && !Leash.Narrow(v)) continue;
                Widened.Remove(npc);
            }
        foreach (var (npc, d) in need)
        {
            if (Widened.TryGetValue(npc, out var had) && had.Need >= d) continue;
            var v = VillagerOf(npc)!;
            var leash = had.Need > 0 ? had.Leash : Leash.Of(v);
            if (double.IsNaN(leash) || d <= leash) continue;
            if (Leash.Widen(v, d)) Widened[npc] = (leash, d);
            else if (!_toldLeash)
            {
                _toldLeash = true;
                Log(LogLevel.Warn, $"routines: villager 0x{npc:x8}: his leash cannot be widened on this build: the game takes him home " +
                                   $"from a place {d:F0} m out (his task is refused HomeReturn)");
            }
        }
    }

    private static WorldPosition? PlaceOf(string mod, uint npc, PlanWindow w)
    {
        if (w.Task == RoutineKind.Job && Workers.TryGetValue(npc, out var worker) && worker.Station.Name == w.Place && worker.Station.Mod.Info.Id == mod)
            return worker.Sent == RoutineNative.WhyNone ? worker.Station.Def.Spots[worker.Spot] : null;
        if (Follows.TryGetValue((mod, npc, w.Place), out var f)) return f.Sent;
        return Points.TryGetValue((mod, npc, w.Place), out var p) ? p : null;
    }

    // ---- the world, mods, rows ------------------------------------------------------------------------------------------------

    // The world stopped (or another one runs): kiln.routines dropped its places and tasks. Jobs at work end without their
    // effect; effects under way finish and their saved rows stay with the world they began in.
    private static void WorldGone()
    {
        foreach (var w in Workers.Values.ToList())
        {
            if (w.Job is { Effect: not null } j) Effects.Add(j);
            w.Job = null;
        }
        Workers.Clear();
        foreach (var s in Stations.Values) Array.Clear(s.Seats);
        Holds.RemoveAll(h => !Effects.Any(j => j.Hold == h));
        Waiting.Clear();
        Since.Clear();
        Follows.Clear();
        Points.Clear();
        Known.Clear();
        Widened.Clear();
        _clock = null;
    }

    private static void Watch(ModContext mod)
    {
        if (!Watched.Add(mod)) return;
        mod.Retiring += () =>
        {
            Watched.Remove(mod);
            Retire(mod.Info.Id);
        };
    }

    // A mod unloads: its stations, places and followers go (kiln.routines drops its places with its owner).
    private static void Retire(string mod)
    {
        foreach (var (key, s) in Stations.Where(x => x.Key.Mod == mod).ToList())
        {
            foreach (var w in Workers.Values.Where(w => w.Station == s).ToList()) Release(w, clearPlace: false);
            Stations.Remove(key);
        }
        foreach (var key in Follows.Keys.Where(k => k.Mod == mod).ToList()) Follows.Remove(key);
        foreach (var key in Points.Keys.Where(k => k.Mod == mod).ToList()) Points.Remove(key);
        foreach (var key in Waiting.Keys.Where(k => k.Mod == mod).ToList()) Waiting.Remove(key);
    }

    private static void ReportRows()
    {
        var flags = Flags();
        if (flags == _rows) return;
        _rows = flags;
        try { BlockCapabilities.ReportTravel(); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // no capability table in this process (a tool, a test)
        }
    }

    internal static void Forget()
    {
        Stations.Clear();
        Workers.Clear();
        Holds.Clear();
        Effects.Clear();
        Live.Clear();
        Since.Clear();
        Waiting.Clear();
        Follows.Clear();
        Points.Clear();
        Known.Clear();
        Widened.Clear();
        Watched.Clear();
        Read.Clear();
        _clock = null;
        _since = 0;
        _session = -1;
        _rows = NotSent;
        _toldLeash = false;
        _tick?.Dispose();
        _tick = null;
        Testing = false;
        Flags = () => RoutineNative.Travel(RoutineNative.T);
        Place = NativePlace;
        Settle = NativeSettle;
        Clock = GameClock;
        TaskOf = NativeTask;
        PositionOf = e => World.TryGetPosition(e, out var p) ? p : null;
        StockOf = (e, item) => Inventory(e)?.Count(item);
        FreeOf = (e, category) => Inventory(e)?.FreeSlots(category);
        Book = RoutineSaves.CurrentBook;
        Session = () => Lifecycle.ServerSession;
        OwnerLoaded = Mods.IsLoaded;
        Leash = new GameLeash();
        VillagerOf = FindVillager;
        Log = BlocksBridge.Log;
    }

    // ---- the game ----------------------------------------------------------------------------------------------------------

    private static int NativePlace(ulong owner, uint npcId, string name, WorldPosition? at, uint why)
    {
        var t = RoutineNative.T;
        if (!RoutineNative.HasTravel(t)) return RoutineNative.Unavailable;
        var bytes = Routines.Utf8(name);
        fixed (byte* n = bytes)
        {
            var str = new NativeStr { Ptr = n, Len = (nuint)bytes.Length };
            if (at is not { } p && why == RoutineNative.WhyNone) return t->SetPlace(owner, npcId, str, null);
            var place = new RoutineNative.Place { Size = (uint)sizeof(RoutineNative.Place), Why = why };
            if (at is { } q) (place.X, place.Y, place.Z) = ((float)q.X, (float)q.Y, (float)q.Z);
            return t->SetPlace(owner, npcId, str, &place);
        }
    }

    private static int NativeSettle(ulong owner, uint npcId, ulong invocation, uint why)
    {
        var t = RoutineNative.T;
        return RoutineNative.HasTravel(t) ? t->SettleJob(owner, npcId, invocation, why) : RoutineNative.Unavailable;
    }

    private static (double Minute, uint Counter)? GameClock()
    {
        try
        {
            return Time.TryGetState(out var s) && double.IsFinite(s.Hours) ? (s.Hours * 60.0, s.ChangeCounter) : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    private static (ulong, RoutineTaskState)? NativeTask(uint npcId) =>
        Routines.InspectId(npcId) is { } s ? (s.Invocation, s.TaskState) : null;

    private static InventoryContents? Inventory(EntityId e)
    {
        if (Read.TryGetValue(e, out var c)) return c;
        try { c = Items.Read(e); }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { c = null; }
        return Read[e] = c;
    }

    private static Villager? FindVillager(uint npcId)
    {
        if (Known.TryGetValue(npcId, out var v)) return v;
        foreach (var x in Villagers.List()) Known.TryAdd(x.NpcId, x);
        return Known.GetValueOrDefault(npcId);
    }
}

/// <summary>The game's leash of a villager, as the routine driver uses it (tests fake it).</summary>
internal interface IRoutineLeash
{
    /// <summary>His leash now: max(targetRadius, bedRadius) + 1 m; NaN unknown.</summary>
    double Of(Villager v);
    /// <summary>Widens it to reach <paramref name="metres"/> from home; false when refused.</summary>
    bool Widen(Villager v, double metres);
    /// <summary>Drops the widening; false when it could not run now.</summary>
    bool Narrow(Villager v);
    /// <summary>His home; null when unreadable or none.</summary>
    WorldPosition? Home(Villager v);
}

/// <summary>The game's: GameVillagers' private ActiveNpcState layer (as Follow and HoldAt use it) under an owner of its own,
/// so neither one's release drops the other's.</summary>
internal sealed class GameLeash : IRoutineLeash
{
    private readonly GameVillagers _game = new("kiln.routines:travel");
    public double Of(Villager v) => _game.LeashOf(v);
    public bool Widen(Villager v, double metres) => _game.Widen(v, metres);
    public bool Narrow(Villager v) => _game.Narrow(v);
    public WorldPosition? Home(Villager v) => GameVillagers.ReadHome(v.Entity, out var h) ? h : null;
}
