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
    /// <summary>Read the published task, or require current work proof before dispatch.</summary>
    internal delegate (ulong Invocation, RoutineTaskState State)? ReadTask(uint npcId, bool forWork);
    internal static ReadTask TaskOf = NativeTask;
    internal static Func<ModContext, EntityId, (EntityRef Ref, ulong Session, uint Generation)?> Capture = CaptureEntity;
    internal static Func<EntityId, WorldPosition?> PositionOf = e => World.TryGetPosition(e, out var p) ? p : null;
    /// <summary>How many of an item an inventory holds, and how many of its slots of a category are empty; null unreadable.</summary>
    internal static Func<EntityId, ItemId, int?> StockOf = CountStock;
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
        public readonly Dictionary<EntityId, (EntityRef Ref, ulong Session, uint Generation)?> Inventories =
            def.Needs.Select(n => n.Inventory).Concat(def.Room.Select(r => r.Inventory)).Distinct().ToDictionary(e => e, e => Capture(mod, e));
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
        public ulong Approach;  // invocation walking to this reservation, before Working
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
        public RoutineBook? SavedIn;
        public Task<RoutineJobOutcome>? Effect;
    }

    private sealed class Follower(ModContext mod, Villager npc, string name, EntityId target)
    {
        public readonly ModContext Mod = mod;
        public readonly Villager Npc = npc;
        public readonly string Name = name;
        public readonly EntityId Entity = target;  // as SetPlace took it (Routines.PlaceOf), also when the capture failed
        public readonly (EntityRef Ref, ulong Session, uint Generation)? Target = Capture(mod, target);
        public WorldPosition? Sent;  // null: TargetGone (or nothing yet)
        public bool Told;
    }

    private const uint NotSent = uint.MaxValue;

    private static readonly Dictionary<(string Mod, string Name), Station> Stations = new();
    private static readonly Dictionary<uint, Worker> Workers = new();
    private static readonly List<Hold> Holds = [];
    private static readonly List<Job> Effects = [];  // includes detached effects and replays
    private static readonly HashSet<Guid> Live = [];  // jobs of this session whose effect began
    private static readonly Dictionary<uint, ulong> Last = new();  // high water per worker, scoped to this world
    private static readonly Dictionary<uint, (Station Station, long Order)> Since = new();  // when each villager began to want his station
    // A station shadows the mod's place until its StationBusy or seat has actually been withdrawn.
    private static readonly Dictionary<(string Mod, uint Npc, string Name), (ulong Owner, bool Restore)> Waiting = new();
    private static readonly Dictionary<(string Mod, uint Npc, string Name), Follower> Follows = new();
    private static readonly Dictionary<(string Mod, uint Npc, string Name), WorldPosition> Points = new();  // SetPlace's
    private static readonly Dictionary<uint, Villager> Known = new();
    private static readonly Dictionary<uint, (Villager Actor, double Leash, double Need, string Mod)> Widened = new();
    private static RoutineBook? _restored;
    private static bool _scanned;
    private static readonly HashSet<ModContext> Watched = [];
    private static readonly Dictionary<EntityId, InventoryContents?> Read = new();
    private static (double Minute, uint Counter)? _clock;
    private static long _since, _session = -1;
    private static uint _rows = NotSent;
    private static IDisposable? _tick, _destroyed;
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

    private static bool Seated(string mod, uint npc, string name) =>
        Workers.TryGetValue(npc, out var w) && w.Station.Name == name && w.Station.Mod.Info.Id == mod ||
        Waiting.ContainsKey((mod, npc, name));

    public static int Send(ulong owner, uint npcId, string name, WorldPosition? at)
    {
        if (Workers.TryGetValue(npcId, out var w) && w.Station.Mod.Owner == owner && w.Station.Name == name ||
            Waiting.Any(x => x.Value.Owner == owner && x.Key.Npc == npcId && x.Key.Name == name)) return RoutineNative.Ok;
        return Place(owner, npcId, name, at, RoutineNative.WhyNone);
    }

    /// <summary>A place SetPlace or ClearPlace set: kept for the leash.</summary>
    public static void Placed(ModContext mod, Villager npc, string name, WorldPosition? at)
    {
        Known[npc.NpcId] = npc;
        if (!Watch(mod)) return;
        if (at is { } p) Points[(mod.Info.Id, npc.NpcId, name)] = p;
        else Points.Remove((mod.Info.Id, npc.NpcId, name));
    }

    public static void Follow(ModContext mod, Villager npc, string name, EntityId target)
    {
        var key = (mod.Info.Id, npc.NpcId, name);
        Points.Remove(key);
        Known[npc.NpcId] = npc;
        if (!Watch(mod)) return;
        // A mod can destroy a target in Pre, after our service tick but before native publication.
        // This handler belongs to the service, independently of the lifetime of the first follower's mod.
        if (_destroyed == null)
        {
            var previous = ModAttribution.Capture();
            previous.SwitchTo(null);
            try { _destroyed = Events.OnBeforeMods<EntityDestroyedEvent>(static e => TargetDestroyed(e.Entity)); }
            finally { previous.Restore(); }
        }
        var f = Follows[key] = new Follower(mod, npc, name, target);
        Track(f, Plans(Book()));
    }

    private static void TargetDestroyed(EntityId entity)
    {
        foreach (var f in Follows.Values)
            if (f.Target?.Ref.Id == entity && !Seated(f.Mod.Info.Id, f.Npc.NpcId, f.Name))
                TargetGone(f);
    }

    public static void Unfollow(string mod, uint npcId, string name)
    {
        Follows.Remove((mod, npcId, name));
        if (Follows.Count == 0) StopWatchingTargets();
    }

    private static void StopWatchingTargets()
    {
        _destroyed?.Dispose();
        _destroyed = null;
    }

    public static int SettleNative(ulong owner, uint npcId, ulong invocation, RoutineJobOutcome outcome)
    {
        if (Effects.Any(j => j.NpcId == npcId && j.Invocation == invocation)) return RoutineNative.NotFound;
        var result = Settle(owner, npcId, invocation, Why(outcome));
        if (result == RoutineNative.Ok)
        {
            Last[npcId] = invocation;
            if (Workers.TryGetValue(npcId, out var w) && w.Job?.Invocation == invocation)
            {
                w.Job = null;
                Yield(w);
            }
        }
        return result;
    }

    public static void Define(ModContext mod, string name, RoutineStation def)
    {
        CheckSession();
        var station = new Station(mod, name, def);
        if (!Watch(mod)) return;
        Undefine(mod.Info.Id, name);
        Stations[(mod.Info.Id, name)] = station;
        // a job of this station whose effect began in an earlier session (or before the mod's reload) and did not end
        if (_restored is { } book && ReferenceEquals(Book(), book)) Replay(book, mod.Info.Id, name);
    }

    public static bool Undefine(string mod, string name)
    {
        if (!Stations.Remove((mod, name), out var s)) return false;
        foreach (var (key, wait) in Waiting.Where(x => x.Key.Mod == mod && x.Key.Name == name).ToList())
        {
            Waiting.Remove(key);
            RestorePlace(wait.Owner, key.Mod, key.Npc, key.Name);
        }
        foreach (var w in Workers.Values.Where(w => w.Station == s).ToList()) Release(w, clearPlace: true);
        foreach (var npc in Since.Where(x => x.Value.Station == s).Select(x => x.Key).ToList()) Since.Remove(npc);
        return true;
    }

    // ---- what Routines' reads answer (tick thread) ------------------------------------------------------------------------

    // What the calls above set belongs to the world that runs now. A world that stopped keeps its values here until the
    // next session's first call or step (CheckSession); a read does not answer them meanwhile, and changes nothing.
    private static bool WorldLive => Session() == _session && (Testing || Lifecycle.Phase is not (ServerPhase.Stopping or ServerPhase.Idle));

    /// <summary>The place SetPlace set for (mod, villager, name), in its own terms: the point, or the entity it follows.</summary>
    public static RoutinePlace? PlaceOf(string mod, uint npcId, string name)
    {
        if (!WorldLive) return null;
        var key = (mod, npcId, name);
        if (Follows.TryGetValue(key, out var f)) return new RoutinePlace { Target = f.Entity };
        return Points.TryGetValue(key, out var p) ? new RoutinePlace { At = p } : null;
    }

    /// <summary>Every place SetPlace set for (mod, villager), by name.</summary>
    public static Dictionary<string, RoutinePlace> PlacesOf(string mod, uint npcId)
    {
        var places = new Dictionary<string, RoutinePlace>(StringComparer.Ordinal);
        if (!WorldLive) return places;
        foreach (var (key, f) in Follows)
            if (key.Mod == mod && key.Npc == npcId) places[key.Name] = new RoutinePlace { Target = f.Entity };
        foreach (var (key, p) in Points)
            if (key.Mod == mod && key.Npc == npcId) places[key.Name] = new RoutinePlace { At = p };
        return places;
    }

    /// <summary>The station (mod, name) as DefineStation kept it, as a copy: the caller cannot change the driver's.</summary>
    public static RoutineStation? StationOf(string mod, string name) =>
        WorldLive && Stations.TryGetValue((mod, name), out var s) ? Copy(s.Def) : null;

    /// <summary>Every station of a mod, by name, as copies.</summary>
    public static Dictionary<string, RoutineStation> StationsOf(string mod)
    {
        var stations = new Dictionary<string, RoutineStation>(StringComparer.Ordinal);
        if (!WorldLive) return stations;
        foreach (var (key, s) in Stations)
            if (key.Mod == mod) stations[key.Name] = Copy(s.Def);
        return stations;
    }

    private static RoutineStation Copy(RoutineStation def) =>
        def with { Spots = def.Spots.ToArray(), Needs = def.Needs.ToArray(), Room = def.Room.ToArray() };

    // ---- the step ---------------------------------------------------------------------------------------------------------

    /// <summary>Kiln.Blocks' data tick: from then on the driver runs every step (its own service tick).</summary>
    public static void Tick() => _tick ??= BlocksBridge.AddTick("kiln blocks routine travel", _ => Step());

    public static void CheckSession()
    {
        var session = Session();
        if (session != _session)
        {
            if (_session != -1) WorldGone();
            _session = session;
        }
    }

    public static void Step()
    {
        ReportRows();
        if (!Testing && (!(Client.IsDedicatedServer || Client.IsHosting) || Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle)) return;
        CheckSession();
        if (Stations.Count == 0 && Waiting.Count == 0 && Effects.Count == 0 && Widened.Count == 0 && Points.Count == 0 && Follows.Count == 0) return;
        Known.Clear();
        _scanned = false;
        Read.Clear();
        var book = Book();
        // A station can register while the book is unavailable, or restore while travel is off.
        // Recover unfinished effects before new work can claim the worker, spot or stock.
        if (book != null && ReferenceEquals(book, _restored) && book.Jobs.Count > Live.Count && Stations.Count > 0)
        {
            ReplayPending(book);
            book = Book();  // a replay ran mod code
        }
        var flags = Flags();
        var plans = Plans(Testing || ReferenceEquals(book, _restored) ? book : null);
        var clock = flags != 0 ? Clock() : null;
        double passed = 0;
        if (clock is { } c && _clock is { } last && last.Counter == c.Counter)
        {
            passed = c.Minute - last.Minute;
            if (passed < 0) passed += RoutinePlan.MinutesPerDay;  // past midnight
        }
        _clock = clock;
        // A completed async take has already changed the inventory. Retire its hold before seating other workers.
        // Even if the clock is unavailable, replay and detached effects must leave the saved book on completion.
        foreach (var j in Effects.ToList())
            if (j.Effect is { IsCompleted: true } && Effects.Remove(j)) Finish(j);
        int minute = clock is { } at ? (int)Math.Floor(at.Minute) % RoutinePlan.MinutesPerDay : -1;
        Seat(plans, minute, flags);
        if (minute >= 0) Work(passed);
        // A station callback can move or destroy another villager's target.
        if (flags != 0)
            foreach (var f in Follows.Values.ToList()) Track(f, plans);
        Reach(plans, minute);
    }

    /// <summary>Set by tests that run without a server world.</summary>
    internal static bool Testing;

    // The plans of the villagers whose routine is bound now (the book's rows whose plan is defined with the saved hash).
    private static Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> Plans(RoutineBook? book)
    {
        var r = new Dictionary<uint, (SavedRoutine, RoutinePlan)>();
        if (book == null) return r;
        foreach (var row in book.Assignments)
            if (!RoutineSaves.WaitingForTravel(row.NpcId) && RoutineRegistry.Find(row.Key)?.Plan is { } plan &&
                plan.ContentHash == row.ContentHash && plan.Version == row.PlanVersion && RoutineIdentity.ModOf(row.Key) == row.Owner)
                r[row.NpcId] = (row, plan);
        return r;
    }

    private static void TargetGone(Follower f)
    {
        if (f.Sent == null && f.Told) return;
        if (Place(f.Mod.Owner, f.Npc.NpcId, f.Name, null, RoutineNative.WhyTargetGone) == RoutineNative.Ok)
            (f.Sent, f.Told) = (null, true);
    }

    // A follower's place: TargetGone while the target is not there; else its point when it moved past the threshold.
    private static void Track(Follower f, Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans)
    {
        var owner = f.Mod.Owner;
        if (Seated(f.Mod.Info.Id, f.Npc.NpcId, f.Name)) { f.Told = false; return; }
        if (f.Target is not { } target || !SameCapture(target, Capture(f.Mod, target.Ref)) || PositionOf(target.Ref) is not { } p || !Walkable(p))
        {
            TargetGone(f);
            return;
        }
        if (f.Told && f.Sent is { } sent && (sent == p ||
            ((float)sent.Y == (float)p.Y && sent.DistanceTo(p) <= HalfRadius(plans, f) &&
             VillagerOf(f.Npc.NpcId) is { } actor && PositionOf(actor.Entity) is { } feet && feet.DistanceTo(sent) > MaxReach(plans, f)))) return;
        if (Place(owner, f.Npc.NpcId, f.Name, p, RoutineNative.WhyNone) == RoutineNative.Ok) (f.Sent, f.Told) = (p, true);
    }

    // Near arrival even a sub-threshold movement can put the target outside the measure.
    private static double MaxReach(Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans, Follower f) =>
        !plans.TryGetValue(f.Npc.NpcId, out var a) ? double.PositiveInfinity :
        a.Plan.Windows.ToArray().Where(w => RoutineKinds.Travels(w.Task) && w.Place == f.Name)
            .Select(w => (w.RadiusMm + (double)w.HeightMm) / 1000).DefaultIfEmpty(double.PositiveInfinity).Max();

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

    private static void Seat(Dictionary<uint, (SavedRoutine Row, RoutinePlan Plan)> plans, int minute, uint flags)
    {
        var want = new Dictionary<uint, Station>();
        if (minute >= 0 && (flags & RoutineNative.TravelJob) != 0 && Stations.Count > 0)
            foreach (var (npc, (row, plan)) in plans)
            {
                if (row.ManualSuspended || VillagerOf(npc) == null) continue;  // a manual command holds him: his spot goes to those at work
                var mod = RoutineIdentity.ModOf(row.Key);
                var station = StationAt(plan, mod, minute);
                if (station == null && plan.TaskAt(plan.Select(minute)) != RoutineKind.GoTo)
                    station = StationAt(plan, mod, (minute + 1) % RoutinePlan.MinutesPerDay);
                if (station != null && station.Mod.Alive) want[npc] = station;
            }
        // Retry an interrupted withdrawal before assigning a new seat, even if the station is gone.
        foreach (var ((mod, npc, name), wait) in Waiting.ToList())
            if (wait.Restore ? flags != 0 : !want.TryGetValue(npc, out var s) || s.Mod.Info.Id != mod || s.Name != name)
            {
                Waiting.Remove((mod, npc, name));
                RestorePlace(wait.Owner, mod, npc, name);
            }
        foreach (var w in Workers.Values.ToList())
            if (!want.TryGetValue(w.NpcId, out var s) || s != w.Station) Release(w, clearPlace: true);
        foreach (var npc in Since.Keys.ToList())
            if (!want.TryGetValue(npc, out var station) || Since[npc].Station != station) Since.Remove(npc);
        foreach (var (npc, s) in want.OrderBy(x => Since.TryGetValue(x.Key, out var t) ? t.Order : long.MaxValue).ThenBy(x => x.Key))
        {
            var key = (s.Mod.Info.Id, npc, s.Name);
            if (Waiting.TryGetValue(key, out var wait) && wait.Restore) continue;
            if (!Since.ContainsKey(npc)) Since[npc] = (s, ++_since);
            if (Effects.Any(j => j.NpcId == npc) && !Workers.ContainsKey(npc))
            {
                SendBusy(s, npc);
                continue;
            }
            if (!Workers.TryGetValue(npc, out var w))
            {
                var spot = Array.FindIndex(s.Seats, id => id == 0);
                while (spot >= 0 && SpotInUse(s, spot))
                    spot = Array.IndexOf(s.Seats, 0u, spot + 1);
                if (spot < 0)
                {
                    SendBusy(s, npc);
                    continue;
                }
                s.Seats[spot] = npc;
                Workers[npc] = w = new Worker(npc, s, spot);
                if (Waiting.Remove(key)) w.Sent = RoutineNative.WhyStationBusy;
                else if (Points.ContainsKey(key) || Follows.ContainsKey(key))
                    Place(s.Mod.Owner, npc, s.Name, null, RoutineNative.WhyNone);  // retire an identical manual job aim
            }
            if (w.Job?.Effect == null) Ready(w);
        }
    }

    // An effect keeps its spot even through a new definition of the station.
    private static bool SpotInUse(Station s, int spot) =>
        Effects.Any(j => j.Station.Mod == s.Mod && j.Station.Name == s.Name && j.Spot == spot);

    // A villager who waits for a spot: his place says StationBusy (no worker holds it for him).
    private static void SendBusy(Station s, uint npc)
    {
        var key = (s.Mod.Info.Id, npc, s.Name);
        if (Waiting.ContainsKey(key)) return;
        var rc = Place(s.Mod.Owner, npc, s.Name, null, RoutineNative.WhyStationBusy);
        if (rc is RoutineNative.Ok or RoutineNative.Unavailable) Waiting[key] = (s.Mod.Owner, rc == RoutineNative.Unavailable);
    }

    // Reserves the next job's stock and room: the spot becomes his place, or his place says why he waits.
    private static void Ready(Worker w)
    {
        var why = Reserve(w.Station, w.Hold);
        if (why != RoutineNative.WhyNone && w.Hold != null)
        {
            Holds.Remove(w.Hold);
            w.Hold = null;
            w.Approach = 0;
            w.Job = null;
        }
        if (w.Sent != why)
        {
            // Late Pre verifies a queued settlement against its original aim. A busy or depleted
            // station preserves that aim, but publishing the next spot would replace its serial.
            // A pending result already makes workCurrent false, so check the published task here.
            if (why == RoutineNative.WhyNone && w.Sent != NotSent && Last.TryGetValue(w.NpcId, out var last) &&
                TaskOf(w.NpcId, forWork: false) == (last, RoutineTaskState.Working)) return;
            var spot = w.Station.Def.Spots[w.Spot];
            if (Place(w.Station.Mod.Owner, w.NpcId, w.Station.Name, why == RoutineNative.WhyNone ? spot : null, why) != RoutineNative.Ok)
            {
                w.Sent = NotSent;
                return;
            }
            w.Sent = why;
        }
        if (why == RoutineNative.WhyNone && w.Hold == null) Holds.Add(w.Hold = new Hold(w.Station.Def));
    }

    // When availability shrinks, older reservations have priority. An effect already in flight
    // keeps its reservation until it resolves, even after the worker leaves.
    private static uint Reserve(Station station, Hold? own, bool replay = false)
    {
        var def = station.Def;
        // A saved effect began before any unstarted work. It may already have spent its
        // stock or filled its slots, so only competing effects need a new availability check.
        var earlier = Effects.Select(j => j.Hold);
        if (!replay) earlier = Holds.TakeWhile(h => h != own).Concat(earlier).Distinct();
        bool Same(EntityId e) => station.Inventories[e] is { } saved && SameCapture(saved, Capture(station.Mod, e));
        foreach (var group in def.Needs.GroupBy(n => (n.Inventory, n.Item)))
        {
            var (inventory, item) = group.Key;
            var held = earlier.SelectMany(h => h.Def.Needs).Where(n => n.Inventory == inventory && n.Item == item).Sum(n => (long)n.Count);
            if (replay && held == 0) continue;
            if (!Same(inventory) || (StockOf(inventory, item) ?? 0) - held < group.Sum(n => (long)n.Count)) return RoutineNative.WhyNoIngredients;
        }
        foreach (var group in def.Room.GroupBy(r => (r.Inventory, r.Category)))
        {
            var (inventory, category) = group.Key;
            var held = earlier.SelectMany(h => h.Def.Room).Where(r => r.Inventory == inventory && r.Category == category).Sum(r => (long)r.Slots);
            if (replay && held == 0) continue;
            if (!Same(inventory) || (FreeOf(inventory, category) ?? 0) - held < group.Sum(r => (long)r.Slots)) return RoutineNative.WhyNoOutputSpace;
        }
        return RoutineNative.WhyNone;
    }

    private static void RestorePlace(ulong owner, string mod, uint npc, string name)
    {
        var key = (mod, npc, name);
        // Retire even an identical aim so a replacement station cannot inherit an unreserved Working invocation.
        // set_place refuses clears too while travel is unavailable. Retain only the key, never the seat or stock.
        if (Place(owner, npc, name, null, RoutineNative.WhyNone) == RoutineNative.Unavailable)
        {
            Waiting[key] = (owner, true);
            return;
        }
        if (Follows.TryGetValue(key, out var f))
        {
            f.Told = false;
            Track(f, Plans(Book()));
        }
        else if (Points.TryGetValue(key, out var p) && Place(owner, npc, name, p, RoutineNative.WhyNone) == RoutineNative.Unavailable)
            Waiting[key] = (owner, true);
    }

    // He leaves the station: his spot frees, a job at work ends without its effect (one whose effect began finishes on its
    // own), his reservation goes.
    private static void Release(Worker w, bool clearPlace)
    {
        Workers.Remove(w.NpcId);
        if (w.Station.Seats[w.Spot] == w.NpcId) w.Station.Seats[w.Spot] = 0;
        if (w.Hold != null && !Effects.Any(j => j.Hold == w.Hold)) Holds.Remove(w.Hold);
        w.Job = null;
        w.Hold = null;
        if (clearPlace)
        {
            var s = w.Station;
            RestorePlace(s.Mod.Owner, s.Mod.Info.Id, w.NpcId, s.Name);
        }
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
        // A failed walk never reaches Working. Rotate its claim too, or an unreachable worker can
        // keep the only spot, ingredient or output slot for the entire window.
        if (e.To is RoutineTaskState.Chosen or RoutineTaskState.Started or RoutineTaskState.Working)
        {
            if (e.Invocation <= Last.GetValueOrDefault(e.NpcId) || e.Invocation < w.Approach ||
                w.Job?.Invocation >= e.Invocation || w.Job?.Effect != null ||
                w.Sent != RoutineNative.WhyNone || w.Hold == null) return;
            if (Book()?.Find(e.NpcId) is not { ManualSuspended: false } row || row.Key != e.Key ||
                row.PlanVersion != e.PlanVersion || row.Revision != e.Revision) return;
            if (e.To != RoutineTaskState.Working)
            {
                w.Job = null;
                w.Approach = e.Invocation;
                return;
            }
            w.Approach = 0;
            w.Job = new Job(Guid.NewGuid(), w.Station, w.NpcId, w.Spot, e.Invocation, task.Minutes, w.Hold);
        }
        else if (w.Job == null && e.Invocation != 0 && w.Approach == e.Invocation &&
                 e.To is RoutineTaskState.Refused or RoutineTaskState.Suspended)
        {
            Last[e.NpcId] = e.Invocation;
            w.Approach = 0;
            Read.Clear();
            Yield(w);
        }
        else if (e.From == RoutineTaskState.Working && w.Job is { } stopped && stopped.Invocation == e.Invocation)
        {
            Last[e.NpcId] = e.Invocation;
            if (stopped.Effect != null)
            {
                // An interrupted asynchronous effect still owns its reservation and spot until it finishes.
                Requeue(w);
                return;
            }
            w.Job = null;
            Yield(w);
        }
    }

    private static void Requeue(Worker w)
    {
        Release(w, clearPlace: false);
        SendBusy(w.Station, w.NpcId);
    }

    private static void Yield(Worker w)
    {
        if (!Workers.TryGetValue(w.NpcId, out var current) || current != w) return;
        Since[w.NpcId] = (w.Station, ++_since);
        if (Waiting.Any(x => !x.Value.Restore && x.Key.Mod == w.Station.Mod.Info.Id && x.Key.Name == w.Station.Name))
            Requeue(w);
        else
        {
            if (w.Hold != null) Holds.Remove(w.Hold);
            w.Hold = null;
            // Already seated workers with an earlier claim on inventory get the next reservation.
            foreach (var other in Workers.Values.Where(x => x.Hold == null && x.Job == null)
                         .OrderBy(x => Since[x.NpcId].Order)) Ready(other);
        }
    }

    private static void Work(double passed)
    {
        foreach (var w in Workers.Values.ToList())
        {
            if (w.Job is not { Effect: null } j || !w.Station.Mod.Alive || !Workers.TryGetValue(w.NpcId, out var current) || current != w) continue;
            // Another worker's callback can re-anchor the clock. Never count minutes without current work evidence.
            if ((Flags() & RoutineNative.TravelJob) == 0 || Clock()?.Counter != _clock?.Counter)
            {
                _clock = null;  // the next readable sample is a new baseline, even with the old counter
                break;
            }
            if (TaskOf(w.NpcId, forWork: true) is not { State: RoutineTaskState.Working } now || now.Invocation != j.Invocation) continue;
            j.Worked += passed;
            if (j.Worked < j.Minutes) continue;
            Read.Clear();
            Ready(w);
            if (w.Job != j || w.Sent != RoutineNative.WhyNone || Book() is not { } book ||
                (!Testing && !ReferenceEquals(book, _restored))) continue;
            Begin(j, book, replay: false);
            // A synchronous take is already reflected in the next read. Release its hold before another worker checks.
            if (j.Effect is { IsCompleted: true } && Effects.Remove(j)) Finish(j);
        }
    }

    private static void Begin(Job j, RoutineBook book, bool replay)
    {
        var mod = j.Station.Mod;
        using var admission = ModAttribution.Admit(mod);
        if (!mod.Alive || admission.Refused || !Live.Add(j.Id)) return;
        j.SavedIn = book;
        if (!replay)
        {
            Last[j.NpcId] = j.Invocation;
            book.Jobs.Add(new SavedJob { Id = j.Id, Mod = mod.Info.Id, Station = j.Station.Name, NpcId = j.NpcId, Spot = j.Spot });
        }
        else
        {
            // A station may return after an approach or a timed job has already claimed
            // its worker or spot. Release unstarted work before entering the replay callback.
            if (Workers.TryGetValue(j.NpcId, out var worker)) Requeue(worker);
            if (Workers.TryGetValue(j.Station.Seats[j.Spot], out var seated)) Requeue(seated);
            Holds.Add(j.Hold);
        }
        Effects.Add(j);  // before entering mod code: Work may replace its own station or start a reload
        var job = new RoutineJob { Id = j.Id, NpcId = j.NpcId, Station = j.Station.Name, Spot = j.Spot, Invocation = j.Invocation, Replay = replay };
        var previous = ModAttribution.Capture();
        previous.SwitchToScheduled(mod);
        try
        {
            j.Effect = j.Station.Def.Work(job) ?? Task.FromResult(RoutineJobOutcome.Failed);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"routines: {mod.Info.Id}: the job {j.Id} at station {j.Station.Name} threw: {e.Message}");
            j.Effect = Task.FromResult(RoutineJobOutcome.Failed);
        }
        finally
        {
            previous.Restore();
            Read.Clear();
        }
    }

    private static void Finish(Job j)
    {
        var outcome = j.Effect!.IsCompletedSuccessfully ? j.Effect.Result : RoutineJobOutcome.Failed;
        if (!j.Effect.IsCompletedSuccessfully)
            Log(LogLevel.Warn, $"routines: {j.Station.Mod.Info.Id}: job {j.Id} failed: {j.Effect.Exception?.GetBaseException().Message ?? "canceled"}");
        if (j.Invocation != 0 && j.Station.Mod.Alive)
        {
            var rc = Settle(j.Station.Mod.Owner, j.NpcId, j.Invocation, Why(outcome));
            if (rc != RoutineNative.Ok)
                Log(LogLevel.Warn, $"routines: job {j.Id} ended after its invocation stopped (settle result {rc})");
        }
        Live.Remove(j.Id);
        j.SavedIn?.Jobs.RemoveAll(s => s.Id == j.Id);
        Holds.Remove(j.Hold);
        Read.Clear();
        if (Workers.TryGetValue(j.NpcId, out var w) && w.Job == j)
        {
            w.Job = null;
            w.Hold = null;
            Yield(w);
        }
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
        CheckSession();
        if (_restored != null && !ReferenceEquals(_restored, book)) WorldGone();
        _restored = book;
        var seen = new HashSet<Guid>();
        book.Jobs.RemoveAll(j => j == null || j.Id == Guid.Empty || j.NpcId == 0 || j.Spot < 0 ||
            string.IsNullOrEmpty(j.Mod) || string.IsNullOrEmpty(j.Station) || !OwnerLoaded(j.Mod) || !seen.Add(j.Id));
        ReplayPending(book);
    }

    private static void ReplayPending(RoutineBook book)
    {
        foreach (var (mod, name) in book.Jobs.Where(j => !Live.Contains(j.Id)).Select(j => (j.Mod, j.Station)).Distinct().ToList())
            Replay(book, mod, name);
    }

    private static void Replay(RoutineBook book, string mod, string name)
    {
        if (!Stations.TryGetValue((mod, name), out var s)) return;
        foreach (var saved in book.Jobs.Where(j => j.Mod == mod && j.Station == name && !Live.Contains(j.Id)).ToList())
        {
            // Each callback can close the world or lose travel, even between jobs at the same station.
            if (!ReferenceEquals(_restored, book) || !ReferenceEquals(Book(), book) || (Flags() & RoutineNative.TravelJob) == 0) return;
            if (!Stations.TryGetValue((mod, name), out var active) || active != s || !s.Mod.Alive) return;
            if (saved.Spot >= s.Seats.Length) continue;  // wait for a definition that can recover this spot
            // A callback already in flight owns both claims. ReplayPending retries the saved id
            // after Finish, including when the callback detached or redefined the station.
            if (Effects.Any(effect => effect.NpcId == saved.NpcId) || SpotInUse(s, saved.Spot)) continue;
            Read.Clear();  // Define can run between steps, after an inventory change
            if (Effects.Count != 0 && Reserve(s, null, replay: true) != RoutineNative.WhyNone) continue;
            var hold = new Hold(s.Def);
            var j = new Job(saved.Id, s, saved.NpcId, saved.Spot, 0, 0, hold);
            Begin(j, book, replay: true);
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
        foreach (var (npc, (actor, leash, _, _)) in Widened.ToList())
            if (!need.TryGetValue(npc, out var d) || d <= leash || VillagerOf(npc)?.Entity != actor.Entity)
            {
                if (!Leash.Narrow(actor) && VillagerOf(npc)?.Entity == actor.Entity) continue;
                Widened.Remove(npc);
            }
        foreach (var (npc, d) in need)
        {
            if (Widened.TryGetValue(npc, out var had) && had.Need >= d) continue;
            var v = VillagerOf(npc)!;
            var leash = had.Need > 0 ? had.Leash : Leash.Of(v);
            if (double.IsNaN(leash) || d <= leash) continue;
            if (Leash.Widen(v, d)) Widened[npc] = (v, leash, d, RoutineIdentity.ModOf(plans[npc].Row.Key));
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
        if (Waiting.ContainsKey((mod, npc, w.Place))) return null;
        if (Follows.TryGetValue((mod, npc, w.Place), out var f)) return f.Sent;
        return Points.TryGetValue((mod, npc, w.Place), out var p) ? p : null;
    }

    // ---- the world, mods, rows ------------------------------------------------------------------------------------------------

    private static void ClearLeashes()
    {
        if (Widened.Count == 0) return;
        Leash.NarrowAll();
        Widened.Clear();
    }

    // No callbacks, reservations, inventory ids or continuations cross a world change.
    // Unfinished ids stay in that world's saved book, never in the next world's live set.
    internal static void WorldGone()
    {
        ClearLeashes();
        Stations.Clear();
        Workers.Clear();
        Holds.Clear();
        Effects.Clear();
        Live.Clear();
        Last.Clear();
        Waiting.Clear();
        Since.Clear();
        Follows.Clear();
        StopWatchingTargets();
        Points.Clear();
        Known.Clear();
        Read.Clear();
        _restored = null;
        _clock = null;
        _scanned = false;
    }

    // False for a mod that has unloaded: what it would set could never go, so the caller sets nothing.
    private static bool Watch(ModContext mod)
    {
        if (Watched.Contains(mod)) return true;
        if (!mod.TryOnRetiring(() =>
            {
                Watched.Remove(mod);
                Retire(mod);
            }))
            return false;
        Watched.Add(mod);
        return true;
    }

    // A mod unloads: its stations, places and followers go (kiln.routines drops its places with its owner).
    private static void Retire(ModContext owner)
    {
        var mod = owner.Info.Id;
        foreach (var j in Effects.Where(j => j.Station.Mod == owner).ToList())
        {
            Effects.Remove(j);
            Holds.Remove(j.Hold);
            Live.Remove(j.Id);
            if (j.Effect is { IsCompleted: true }) j.SavedIn?.Jobs.RemoveAll(s => s.Id == j.Id);
        }
        foreach (var npc in Since.Where(x => x.Value.Station.Mod == owner).Select(x => x.Key).ToList()) Since.Remove(npc);
        foreach (var (key, s) in Stations.Where(x => x.Value.Mod == owner).ToList())
        {
            foreach (var w in Workers.Values.Where(w => w.Station == s).ToList()) Release(w, clearPlace: false);
            Stations.Remove(key);
        }
        foreach (var key in Follows.Keys.Where(k => k.Mod == mod).ToList()) Follows.Remove(key);
        if (Follows.Count == 0) StopWatchingTargets();
        foreach (var key in Points.Keys.Where(k => k.Mod == mod).ToList()) Points.Remove(key);
        foreach (var key in Waiting.Keys.Where(k => k.Mod == mod).ToList()) Waiting.Remove(key);
        foreach (var (npc, widened) in Widened.Where(x => x.Value.Mod == mod).ToList())
            if (Leash.Narrow(widened.Actor)) Widened.Remove(npc);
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
        Last.Clear();
        _restored = null;
        _scanned = false;
        Since.Clear();
        Waiting.Clear();
        Follows.Clear();
        StopWatchingTargets();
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
        Capture = CaptureEntity;
        PositionOf = e => World.TryGetPosition(e, out var p) ? p : null;
        StockOf = CountStock;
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
            return Time.TryGetState(out var s) && s.Hours is >= 0 and <= 24 ? (s.Hours * 60.0, s.ChangeCounter) : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    private static (ulong, RoutineTaskState)? NativeTask(uint npcId, bool forWork) =>
        Routines.InspectId(npcId, forWork) is { } s ? (s.Invocation, s.TaskState) : null;

    // Loaded entities can have an EntityRef serial of zero. Also bind the server ECS generation and session.
    private static (EntityRef Ref, ulong Session, uint Generation)? CaptureEntity(ModContext mod, EntityId e)
    {
        using var admission = ModAttribution.Admit(mod);
        if (!mod.Alive || admission.Refused) return null;
        var previous = ModAttribution.Capture();
        previous.SwitchToScheduled(mod);
        try
        {
            var opened = WorldConcurrent.Open(e);
            if (!opened.IsOk || opened.Value.Session == 0) return null;
            var reference = EntityRef.Of(e);
            return reference.IsNone ? null : (reference, opened.Value.Session, opened.Value.Generation);
        }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { return null; }
        finally { previous.Restore(); }
    }

    private static int? CountStock(EntityId e, ItemId item)
    {
        try { return Inventory(e)?.Count(item); }
        catch (OverflowException) { return null; }
    }

    private static InventoryContents? Inventory(EntityId e)
    {
        if (Read.TryGetValue(e, out var c)) return c;
        try
        {
            c = Items.Read(e);
            // An uninitialized setup has no meaningful slots. Missing links otherwise look like empty slots.
            if (c is not { Initialized: true } || c.Inventories.Any(link => !World.Has(link.Inventory, "Inventory"))) c = null;
        }
        catch (Exception x) when (x is KilnUnavailableException or InvalidOperationException) { c = null; }
        return Read[e] = c;
    }

    private static Villager? FindVillager(uint npcId)
    {
        if (!_scanned)
        {
            Known.Clear();
            foreach (var group in Villagers.List().GroupBy(x => x.NpcId))
                if (group.Count() == 1) Known.Add(group.Key, group.First());
            _scanned = true;
        }
        return Known.GetValueOrDefault(npcId);
    }

    // The same capture: session, generation (kiln.world's incarnation while its ledger runs) and ref. A ref serial of
    // kiln.world's incarnation and one without a serial (kiln.world had no answer for EntityRef.Of at that capture) are
    // the same entity: the generation already tells (1.0, IdentitySources.SameEntity).
    internal static bool SameCapture((EntityRef Ref, ulong Session, uint Generation) saved, (EntityRef Ref, ulong Session, uint Generation)? now) =>
        now is { } n && n.Session == saved.Session && n.Generation == saved.Generation && IdentitySources.SameEntity(saved.Ref, n.Ref);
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
    void NarrowAll();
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
    public void NarrowAll() => _game.NarrowAll();
    public WorldPosition? Home(Villager v) => GameVillagers.ReadHome(v.Entity, out var h) ? h : null;
}
