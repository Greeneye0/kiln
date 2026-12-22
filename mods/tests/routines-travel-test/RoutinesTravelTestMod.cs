// SPDX-License-Identifier: MIT
// Two starts of a disposable server with one save. The coordinator owns both starts and the clean stop.
// Only the bot moves to keep the world awake. The sole forced villager move is the teleport refusal control.
// lab_driver.py validates every mandatory check and matches the saved work to a new server process.
using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace RoutinesTravelTest;

public sealed class TravelTestRun
{
    public int Run { get; set; }
    public Guid Scenario { get; set; }
    public Guid Applied { get; set; }
    public int Mutations { get; set; }
    public Guid PendingJob { get; set; }
    public uint Worker { get; set; }
    public ulong Ticket { get; set; }
    public ulong PaidStep { get; set; }
}

public sealed class RoutinesTravelTestMod : Mod
{
    private const string Me = "routines-travel-test", BotName = "Travel Bot";
    private const double Radius = 4, Height = 2;
    private static readonly WorldPosition Base = new(2996, 902.6, 1545);  // open, level ground in a new world (build-test's plateau)

    private BlockHandle<RoutineBlock> _go = null!, _work = null!, _slow = null!;
    private readonly List<RoutineTaskChangedEvent> _tasks = [];
    private readonly List<RoutineAssignmentChangedEvent> _assignments = [];
    private readonly List<RoutineJob> _jobs = [];
    private readonly List<RoutineJob> _replays = [];
    private readonly Dictionary<uint, Villager> _actors = [];
    private readonly Dictionary<uint, ConcurrentEntity> _lives = [];
    private ConcurrentEntity _chest;
    private readonly List<ItemCostSettledEvent> _costs = [];
    private WorldPosition[] _bench = [];
    private readonly Dictionary<RoutineTaskChangedEvent, (WorldPosition Feet, WorldPosition Bot, byte Count)> _arrivals = [];
    private readonly Dictionary<(uint Npc, ulong Invocation), int> _effects = [];
    private readonly Dictionary<uint, ulong> _working = [];
    private bool _together;
    private ulong _goRevision;
    private TravelTestRun? _run;
    private WorldLoadedEvent? _loaded;
    private int _bot;
    private int _pass, _fail;

    private void Info(string s) => Log.Info($"{Me}: INFO {s}");

    private void Check(bool ok, string name, string detail = "")
    {
        if (!ok) throw new InvalidOperationException($"{name} {detail}");
        ++_pass;
        Log.Info($"{Me}: PASS {name} {detail}".TrimEnd());
    }

    private static byte Counter(Villager v) => World.TryRead<byte>(v.Entity, "TeleportCount", out var count)
        ? count : throw new InvalidOperationException($"no teleport counter for {v.Entity}");

    private WorldPosition Feet(Villager v)
    {
        if (!_lives.TryGetValue(v.NpcId, out var life) || life.Id != v.Entity || WorldConcurrent.Validate(life) != ReadStatus.Ok ||
            Villagers.Of(v.Entity)?.NpcId != v.NpcId || World.Position(v.Entity) is not { } p)
            throw new InvalidOperationException($"lost worker {v.NpcId}/{v.Entity}");
        return p;
    }

    private WorldPosition Target() => World.Position(Bot()) ?? throw new InvalidOperationException("lost bot position");

    private static ConcurrentEntity Open(EntityId id) => WorldConcurrent.Open(id) is { IsOk: true } found
        ? found.Value : throw new InvalidOperationException($"missing server generation for {id}");

    [Subscribe]
    private void OnCost(ItemCostSettledEvent e) => _costs.Add(e);

    // Later saves update Saves.Status. Only the load event attests the generation that came back.
    [Subscribe]
    private void OnLoaded(WorldLoadedEvent e) => _loaded = e;

    [Subscribe]
    private void OnTask(RoutineTaskChangedEvent e)
    {
        if (e.Teardown || !_actors.TryGetValue(e.NpcId, out var v) || !e.Key.StartsWith(Me + ":", StringComparison.Ordinal)) return;
        _tasks.Add(e);
        if (e.Key == Me + ":go" && e.Task is GoToTask && e.To == RoutineTaskState.Completed && !Bot().IsNone)
            _arrivals[e] = (Feet(v), Target(), Counter(v));
        if (e.Key == Me + ":work" && e.Task is JobTask { Station: "bench" })
        {
            if (e.To == RoutineTaskState.Working) _working[e.NpcId] = e.Invocation;
            else if (e.From == RoutineTaskState.Working) _working.Remove(e.NpcId);
            if (_working.Count == 2 && _working.All(x =>
                Routines.Inspect(_actors[x.Key]) is { TaskState: RoutineTaskState.Working, Key: Me + ":work" } current &&
                current.Invocation == x.Value) && _bench.Length == 2 &&
                _bench.All(spot => _actors.Values.Count(actor => Within(Feet(actor), spot)) == 1)) _together = true;
        }
        Info($"task event {e}");
    }

    [Subscribe]
    private void OnAssignment(RoutineAssignmentChangedEvent e)
    {
        if (e.Teardown || !_actors.ContainsKey(e.After.NpcId) || e.After.Owner != Me) return;
        _assignments.Add(e);
        Info($"assignment event {e}");
    }

    public override void OnLoad()
    {
        _go = Blocks.Define("go", new RoutineBlock
        {
            Windows = [new RoutineWindow(0, 0, new GoToTask { Place = "spot", Radius = Radius, Height = Height }, AllDay: true)],
            Fallback = new IdleTask(),
        });
        _work = Blocks.Define("work", new RoutineBlock
        {
            Windows = [new RoutineWindow(0, 0, new JobTask { Station = "bench", Radius = Radius, Height = Height, Minutes = 5 }, AllDay: true)],
            Fallback = new IdleTask(),
        });
        _slow = Blocks.Define("slow", new RoutineBlock
        {
            Windows = [new RoutineWindow(0, 0, new JobTask { Station = "kiln", Radius = Radius, Height = Height, Minutes = 1 }, AllDay: true)],
            Fallback = new IdleTask(),
        });
        _ = RunGuarded();
    }

    public override void OnUnload()
    {
        try
        {
            if (_bot != 0 && LabBots.Info(_bot) is { Ended: false }) LabBots.Leave(_bot);
        }
        catch { }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    // Waits on the tick thread until `done` holds, at most `seconds` of real time.
    private async Task<bool> Until(Func<bool> done, double seconds)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed.TotalSeconds > seconds) return false;
            await Steps(1);
        }
        return true;
    }

    private async Task RunGuarded()
    {
        try { await Run(); }
        catch (Exception e)
        {
            ++_fail;
            Log.Info($"{Me}: FAIL {e}");
        }
        Log.Info($"{Me}: RUN{_run?.Run ?? 0} DONE pass={_pass} fail={_fail} job={_run?.PendingJob:N} worker={_run?.Worker}");
    }

    // ---- the bot ------------------------------------------------------------------------------------------------------

    private EntityId Bot() => _bot != 0 && LabBots.Info(_bot) is { InGame: true } b ? b.Entity : EntityId.None;

    private async Task<bool> JoinBot()
    {
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            _bot = LabBots.Join(BotName);
            await Until(() => LabBots.Info(_bot) is { InGame: true } or { Ended: true }, 240);
            if (LabBots.Info(_bot) is { InGame: true })
            {
                LabBots.SetReady(_bot);
                await Until(() => World.Position(Bot()) is not null, 60);
                return World.Position(Bot()) is not null;
            }
            // a lab's first start may still stream the world in: no spawn position yet
            Info($"bot join {attempt}: {LabBots.Info(_bot)?.Reason}");
            if (LabBots.Info(_bot) is { Ended: false })
            {
                LabBots.Leave(_bot);
                if (!await Until(() => LabBots.Info(_bot) is null or { Ended: true }, 90)) return false;
            }
            await Steps(1800);
        }
        return false;
    }

    private async Task<bool> MoveBot(WorldPosition to)
    {
        var bot = Bot();
        if (bot.IsNone) return false;
        var t = await Teleport.To(bot, to, new TeleportOptions { FindGround = true, Checkpoint = true });
        Info($"bot teleport: {t}");
        if (!t.Moved || _bot == 0 || LabBots.Info(_bot) is not { InGame: true }) return false;
        LabBots.SetCamera(_bot, t.Position with { Y = t.Position.Y + 2 }, Quaternion.Identity);
        await Steps(60);
        return true;
    }

    // ---- the run ------------------------------------------------------------------------------------------------------

    private async Task Run()
    {
        for (var i = 0; !Spawn.WorldRunning && i < 6000; i++) await Steps(1);
        await Steps(120);
        _run = WorldData.Get<TravelTestRun>(Me);
        _run.Run++;
        if (_run.Run == 1) _run.Scenario = Guid.NewGuid();
        using var process = Process.GetCurrentProcess();
        Log.Info($"{Me}: RUN{_run.Run} BEGIN scenario={_run.Scenario:N} boot={process.StartTime.ToUniversalTime().Ticks} pid={process.Id}");
        Check(_run.Run is 1 or 2 && Saves.Available && Saves.WorldDataReady &&
            Capabilities.Is("routines.anchors") && Capabilities.Is("routines.jobs") &&
            await Until(() => Items.Available && ItemCosts.StacksAvailable, 60), "capabilities");
        if (_run.Run == 2)
        {
            await Replayed();
            return;
        }
        Check(Capabilities.Is(LabBots.Capability) && LabBots.Status().Available && await JoinBot(), "bot");
        Check(await MoveBot(Base with { X = Base.X + 14, Y = Base.Y + 2 }), "base");
        var bot = Bot();
        var a = await SpawnActor("Townsfolk_Male_villager_04_AntonGodwin", 0);
        var b = await SpawnActor("Townsfolk_Male_villager_02_RamoneJones", 4);
        var all = Villagers.List();
        Check(a.NpcId != 0 && b.NpcId != 0 && a.NpcId != b.NpcId && a.Entity != b.Entity &&
            _actors.Values.All(v => all.Single(x => x.NpcId == v.NpcId).Entity == v.Entity),
            "actors", $"first={a.NpcId} second={b.NpcId}");

        await Arrives(a, bot);
        await Moves(a, bot);
        await ManualAndResume(a, bot);
        await OtherFloor(a);
        await TeleportMidWalk(a, bot);
        await TargetGone(a);
        await Workers(a, b);
        await PendingEffect(a);
    }

    private async Task<Villager> SpawnActor(string template, double dx)
    {
        var npc = Knowledge.FindNpc(template);
        if (npc is { Unlocked: not true })
        {
            await Knowledge.World.Grant(npc.Unlock.Id, Math.Max(1u, npc.Unlock.CompareValue));
            await Steps(10);
        }
        var e = await Spawn.Entity(template, Base with { X = Base.X + dx }, 90, new SpawnOptions { Flags = SpawnFlags.NoTrack });
        var life = Open(e);
        await Steps(60);
        var actor = Villagers.Of(e) ?? throw new InvalidOperationException($"no villager for {template} ({e})");
        _actors.Add(actor.NpcId, actor);
        _lives.Add(actor.NpcId, life);
        Info($"{template} {e} npc={actor.NpcId} at {Feet(actor)}");
        return actor;
    }

    private static WorldPosition Ground(WorldPosition p) =>
        Queries.GroundBelow(p with { Y = p.Y + 3 }, 15).Hit?.Position ??
            throw new InvalidOperationException($"no voxel floor for {p}");

    private IEnumerable<RoutineTaskChangedEvent> Go(Villager v, int from) =>
        _tasks.Skip(from).Where(e => e.NpcId == v.NpcId && e.Key == Me + ":go" && e.Revision == _goRevision &&
            e.Task is GoToTask { Place: "spot" } && e.Invocation != 0);

    private static bool Within(WorldPosition a, WorldPosition b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z) <= Radius * Radius && Math.Abs(a.Y - b.Y) <= Height;

    private static string Point(WorldPosition p) => FormattableString.Invariant($"({p.X:R},{p.Y:R},{p.Z:R})");

    private (int Mark, WorldPosition Feet, byte Count) Before(Villager v) => (_tasks.Count, Feet(v), Counter(v));

    private async Task Arrival(Villager v, (int Mark, WorldPosition Feet, byte Count) start, EntityId bot, string name)
    {
        RoutineTaskChangedEvent? done = null;
        if (!await Until(() => (done = Go(v, start.Mark).FirstOrDefault(e => e.To == RoutineTaskState.Completed)) != null, 120))
            throw new InvalidOperationException($"{name} timed out {Routines.Inspect(v)}");
        var at = _arrivals[done!];  // observed inside the event, before any later movement
        var events = Go(v, start.Mark).TakeWhile(e => e != done).Where(e => e.Invocation == done!.Invocation).ToList();
        Check(bot == Bot() && events.LastOrDefault()?.To == RoutineTaskState.Started &&
            !Within(start.Feet, at.Bot) && Within(at.Feet, at.Bot) && at.Count == start.Count &&
            at.Feet.DistanceTo(at.Bot) < start.Feet.DistanceTo(at.Bot), name,
            $"npc={v.NpcId} task={done!.Invocation} before={Point(start.Feet)} after={Point(at.Feet)} target={Point(at.Bot)} counters={start.Count},{at.Count}");
    }

    private async Task Arrives(Villager a, EntityId bot)
    {
        var r = await Routines.Assign(a, _go);
        Check(r.Ok && r.NpcId == a.NpcId, "assigned", $"{r.Reason}");
        _goRevision = r.Revision;
        var start = Before(a);
        Routines.SetPlace(a, "spot", bot);
        await Arrival(a, start, bot, "walk");
    }

    private async Task Moves(Villager a, EntityId bot)
    {
        var before = Target();
        var start = Before(a);
        Check(await MoveBot(Base with { X = Base.X + 26, Y = Base.Y + 2, Z = Base.Z + 6 }) &&
            Target().DistanceTo(before) > 2 * Radius && !Within(start.Feet, Target()), "moved");
        await Arrival(a, start, bot, "follow");
    }

    private async Task ManualAndResume(Villager a, EntityId bot)
    {
        var from = _assignments.Count;
        var mark = _tasks.Count;
        a.GoTo(Ground(Target() with { X = Target().X - 14 }));
        Check(await Until(() => _assignments.Skip(from).Any(e => e.After.NpcId == a.NpcId && e.After.Key == Me + ":go" &&
            e.After.Assignment == RoutineAssignmentState.ManualSuspended), 30), "manual");
        Check(await Until(() => Feet(a).DistanceTo(Target()) > Radius + 3 && !Within(Feet(a), Target()), 90) &&
            !_tasks.Skip(mark).Any(e => e.NpcId == a.NpcId && e.Key == Me + ":go" && e.To == RoutineTaskState.Completed), "yield");
        var start = Before(a);
        var r = await Routines.Resume(a);
        Check(r.Ok && r.NpcId == a.NpcId && r.Revision > _goRevision, "resume");
        _goRevision = r.Revision;
        await Arrival(a, start, bot, "return");
    }

    private async Task OtherFloor(Villager a)
    {
        // Inside both numeric tolerances, but with the entire support cell in midair.
        var feet = Feet(a);
        var air = feet with { Y = feet.Y + 1.5 };
        var probe = Queries.GroundBelow(air with { Y = air.Y + 0.5 }, 1);
        Check(Within(feet, air) && probe is { Ok: true, Hit: null }, "unsupported-setup");
        var mark = _tasks.Count;
        Routines.SetPlace(a, "spot", air);
        Check(await Until(() => Go(a, mark).Any(e => e.From == RoutineTaskState.Started &&
            e.To == RoutineTaskState.Refused && e.Reason == "Unreachable"), 90) &&
            Go(a, mark).All(e => e.To != RoutineTaskState.Completed) && Within(Feet(a), air), "unsupported");
        mark = _tasks.Count;
        var above = Target() with { Y = Target().Y + 4 };
        Routines.SetPlace(a, "spot", above);
        Check(await Until(() => Go(a, mark).Any(e => e.To == RoutineTaskState.Refused &&
            e.Reason is "OtherFloor" or "ShortOfPlace" or "Unreachable"), 90) &&
            Go(a, mark).All(e => e.To != RoutineTaskState.Completed) && !Within(Feet(a), above), "floor");
    }

    private async Task TeleportMidWalk(Villager a, EntityId bot)
    {
        var far = Ground(Target() with { X = Target().X + 20 });
        var mark = _tasks.Count;
        Routines.SetPlace(a, "spot", far);
        RoutineTaskChangedEvent? walk = null;
        Check(await Until(() => (walk = Go(a, mark).FirstOrDefault(e => e.To == RoutineTaskState.Started)) != null, 45),
            "teleport-start");
        await Steps(20);
        var count = Counter(a);
        Check(!Within(Feet(a), far) && Routines.Inspect(a) is { TaskState: RoutineTaskState.Started } task &&
            task.Invocation == walk!.Invocation, "teleport-outside");
        var t = await Teleport.To(a.Entity, far with { Y = far.Y + 1 }, new TeleportOptions { FindGround = true });
        var landed = Counter(a);
        Check(t.Moved && Within(Feet(a), far) && landed != count, "teleport-landed",
            $"npc={a.NpcId} task={walk!.Invocation} counters={count},{landed}");
        Check(await Until(() => Go(a, mark).Any(e => e.Invocation == walk!.Invocation &&
            e.To is RoutineTaskState.Suspended or RoutineTaskState.Refused && e.Reason is "Teleported" or "HomeReturn"), 30),
            "teleport-refused", $"task={walk.Invocation}");
        RoutineTaskChangedEvent? retry = null;
        Check(await Until(() => (retry = Go(a, mark).FirstOrDefault(e => e.Invocation > walk.Invocation &&
            e.To == RoutineTaskState.Refused && e.Reason == "Teleported")) != null, 90) &&
            Go(a, mark).All(e => e.To != RoutineTaskState.Completed), "teleport-retry", $"task={retry?.Invocation}");
        var start = Before(a);
        Routines.SetPlace(a, "spot", bot);
        await Arrival(a, start, bot, "walk-back");
    }

    private async Task TargetGone(Villager a)
    {
        var mark = _tasks.Count;
        var old = Open(Bot());
        LabBots.Leave(_bot);
        Check(await Until(() => LabBots.Info(_bot) is null or { Ended: true }, 90), "left");
        Check(await JoinBot() && await MoveBot(Base with { X = Base.X + 14, Y = Base.Y + 2 }) &&
            Open(Bot()) != old && await Until(() => WorldConcurrent.Validate(old) is ReadStatus.Stale or ReadStatus.Absent, 90), "rejoined");
        Check(await Until(() => Go(a, mark).Any(e => e.Reason == "TargetGone"), 90) &&
            Go(a, mark).All(e => e.To != RoutineTaskState.Completed), "gone");
    }

    private async Task Workers(Villager a, Villager b)
    {
        var p = Target();
        WorldPosition[] spots = [Ground(p with { X = p.X + 5 }), Ground(p with { X = p.X - 5 })];
        _bench = spots;
        var mark = _tasks.Count;
        var counters = _actors.ToDictionary(x => x.Key, x => Counter(x.Value));
        Routines.DefineStation("bench", new RoutineStation
        {
            Spots = spots,
            Work = job =>
            {
                RequireOwner();
                _jobs.Add(job);
                var actor = _actors[job.NpcId];
                if (job.Replay || job.Station != "bench" || job.Id == Guid.Empty || job.Invocation == 0 ||
                    _working.GetValueOrDefault(job.NpcId) != job.Invocation || !Within(Feet(actor), spots[job.Spot]) ||
                    Counter(actor) != counters[job.NpcId])
                    throw new InvalidOperationException($"wrong or displaced worker {job}");
                _effects.Add((job.NpcId, job.Invocation), _tasks.Count);
                Info($"effect {job.Id} worker={job.NpcId} spot={job.Spot} task={job.Invocation}");
                return Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        var left = await Routines.Assign(a, _work);
        var right = await Routines.Assign(b, _work);
        Check(left.Ok && right.Ok, "workers-assigned");
        bool Bench(RoutineTaskChangedEvent e) => e.Key == Me + ":work" && e.Task is JobTask { Station: "bench" } &&
            (e.NpcId == a.NpcId && e.Revision == left.Revision || e.NpcId == b.NpcId && e.Revision == right.Revision);
        bool Complete() => _actors.Keys.All(id => _tasks.Skip(mark).Count(e => Bench(e) && e.NpcId == id &&
            e.To == RoutineTaskState.Completed) >= 2) && _tasks.Skip(mark).Count(e => Bench(e) &&
            e.To == RoutineTaskState.Completed) == _jobs.Count;
        Check(await Until(Complete, 420), "workers-complete", $"effects={_jobs.Count}");
        var completed = _tasks.Skip(mark).Where(e => Bench(e) && e.To == RoutineTaskState.Completed).ToList();
        Check(_together && _jobs.Select(j => j.Spot).Distinct().Count() == 2 &&
            _jobs.GroupBy(j => j.NpcId).All(g => g.Select(j => j.Spot).Distinct().Count() == 1), "simultaneous",
            $"first={a.NpcId} spot={_jobs.First(j => j.NpcId == a.NpcId).Spot} second={b.NpcId} spot={_jobs.First(j => j.NpcId == b.NpcId).Spot}");
        Check(_jobs.Count == _effects.Count && _jobs.Select(j => j.Id).Distinct().Count() == _jobs.Count &&
            completed.Select(e => (e.NpcId, e.Invocation)).ToHashSet().SetEquals(_effects.Keys) &&
            completed.All(e => _effects[(e.NpcId, e.Invocation)] <= _tasks.IndexOf(e) &&
                _tasks.Take(_effects[(e.NpcId, e.Invocation)]).Skip(mark).Count(w => Bench(w) && w.NpcId == e.NpcId &&
                    w.Invocation == e.Invocation && w.To == RoutineTaskState.Working) == 1), "effects-once",
            $"first={_jobs.Count(j => j.NpcId == a.NpcId)} second={_jobs.Count(j => j.NpcId == b.NpcId)}");
        Check((await Routines.Remove(b)).Ok && (await Routines.Remove(a)).Ok && Routines.RemoveStation("bench") &&
            _jobs.Count == completed.Count, "released");
    }

    private void RequireOwner()
    {
        if (!ReferenceEquals(WorldData.Get<TravelTestRun>(Me), _run))
            throw new InvalidOperationException("station callback did not enter the owning mod's world data");
    }

    // A reused entity id must never become the test chest while waiting for inventory initialization or a receipt.
    private InventoryContents? ReadChest(EntityId id)
    {
        if (_chest.Id != id || WorldConcurrent.Validate(_chest) != ReadStatus.Ok)
            throw new InvalidOperationException($"lost test chest {id}");
        return Items.Read(id);
    }

    private async Task<ItemSelection> Supply(int count)
    {
        var chest = await Spawn.Entity("LootChest_Random_Cairn_Sarcophagus_Wood", Base with { Z = Base.Z + count + 4 });
        _chest = Open(chest);
        if (!await Until(() => ReadChest(chest) is { Initialized: true } c && c.FreeSlots() >= 2, 60))
            throw new InvalidOperationException($"test chest {chest} did not initialize");
        var logs = Items.Lookup("Material_T1_Wood_Logs")!.Id;
        var before = ReadChest(chest)!;
        var occupied = before.Slots.Where(s => !s.IsEmpty).Select(s => s.Slot).ToHashSet();
        var given = await Items.Give(chest, logs, count, options: GiveOptions.NoMerge);
        var after = ReadChest(chest)!;
        if (given.Status != ItemsStatus.Done || after.Count(logs) != before.Count(logs) + count)
            throw new InvalidOperationException($"could not seed {count} logs in {chest}");
        var slot = after.Slots.Single(s => !occupied.Contains(s.Slot) && s.Item == logs && s.Count == count);
        return ItemSelection.Of(EntityRef.Of(chest), slot);
    }

    private int Remaining(ItemSelection pick) => ReadChest(pick.InventoryOwner)?.Slots
        .SingleOrDefault(s => s.Slot == pick.Slot && s.Item == pick.ExpectedItem && !s.IsEmpty)?.Count ?? -1;

    private static bool Paid(CostReceipt r, Guid id, ItemId item) =>
        r is { Committed: true, Uncertain: false, Taken: 1, Requested: 1, Disposition: CostDisposition.Exact,
            Kind: CostKind.StackTake, Selection.ExpectedCount: 5, NativeTicket: > 0, Step: > 0 } && r.RequestId == id && r.Item == item;

    private string Origin(CostReceipt receipt)
    {
        var settled = _costs.Single(e => e.Receipt.RequestId == receipt.RequestId);
        if (settled.Origin != Me || settled.Receipt != receipt) throw new InvalidOperationException($"wrong settlement {settled}");
        return settled.Origin;
    }

    // A mod-owned mutation and its idempotency key live together in the world's save.
    private void Apply(Guid id)
    {
        if (_run!.Applied == id) return;
        _run.Applied = id;
        ++_run.Mutations;
    }

    private async Task PendingEffect(Villager a)
    {
        var p = Target();
        var spot = Ground(p with { X = p.X + 3 });
        var stock = await Supply(5);
        var never = new TaskCompletionSource<RoutineJobOutcome>();
        var began = new List<RoutineJob>();
        var mark = _tasks.Count;
        var counter = Counter(a);
        Exception? error = null;
        CostReceipt? paid = null, rejected = null, refund = null;
        Routines.DefineStation("kiln", new RoutineStation
        {
            Spots = [spot],
            Needs = [new RoutineStock(stock.InventoryOwner, stock.ExpectedItem, 1)],
            Room = [new RoutineRoom(stock.InventoryOwner, 1)],
            Work = async job =>
            {
                try
                {
                    RequireOwner();
                    began.Add(job);
                    if (began.Count > 2 || job.Replay || job.Spot != 0 || job.NpcId != a.NpcId || job.Invocation == 0 ||
                        !Within(Feet(a), spot) || Counter(a) != counter || Remaining(stock) != 5)
                        throw new InvalidOperationException($"invalid station attempt {job}");
                    var take = await ItemCosts.Take(stock, 1, job.Id);
                    RequireOwner();
                    if (!Paid(take, job.Id, stock.ExpectedItem) || Remaining(stock) != 4)
                        throw new InvalidOperationException($"invalid station debit {take}");
                    if (began.Count == 1)
                    {
                        // The test mod compensates a rejected job. Kiln must report failure and start a new invocation.
                        rejected = take;
                        refund = await ItemCosts.Refund(take, Guid.NewGuid());
                        RequireOwner();
                        var again = await ItemCosts.Refund(take, Guid.NewGuid());
                        if (refund is not { Committed: true, Uncertain: false, Taken: 1, Kind: CostKind.StackRefund } || refund.RefundOf != job.Id ||
                            again.Committed || again.Refusal != CostRefusal.AlreadyRefunded || Remaining(stock) != 5)
                            throw new InvalidOperationException($"invalid compensation {refund} / {again}");
                        return RoutineJobOutcome.Failed;
                    }
                    _run!.PendingJob = job.Id;
                    _run.Worker = job.NpcId;
                    _run.Ticket = take.NativeTicket;
                    _run.PaidStep = take.Step;
                    Apply(job.Id);
                    paid = take;
                }
                catch (Exception e) { error = e; }
                return await never.Task;
            },
        });
        var r = await Routines.Assign(a, _slow);
        Check(r.Ok, "pending-assigned");
        await Until(() => paid != null || error != null, 300);
        if (error != null) throw new InvalidOperationException("station callback failed", error);
        var events = _tasks.Skip(mark).Where(e => e.NpcId == a.NpcId && e.Key == Me + ":slow" && e.Revision == r.Revision).ToList();
        Check(paid != null && began.Count == 2 && began[0].Id != began[1].Id && began[0].Invocation != began[1].Invocation &&
            began.All(j => events.Count(e => e.Invocation == j.Invocation && e.To == RoutineTaskState.Working) == 1), "pending-started");
        // A world save may have settled the task quietly. Its event follows at the next normal ItemCosts pump.
        if (!await Until(() => _costs.Any(e => e.Receipt.RequestId == paid!.RequestId), 10))
            throw new InvalidOperationException("missing cost settlement");
        Check(refund != null && rejected != null && Origin(rejected) == Me && events.Count(e => e.Invocation == began[0].Invocation &&
            e.To == RoutineTaskState.Refused && e.Reason == "JobFailed") == 1 && events.All(e => e.To != RoutineTaskState.Completed),
            "rollback", $"job={began[0].Id:N} owner={Origin(refund!)} before=5 paid=4 refunded=5");
        var debit = paid!;
        Check(debit.RequestId == _run!.PendingJob && Remaining(stock) == 4, "debit",
            $"job={debit.RequestId:N} owner={Origin(debit)} ticket={debit.NativeTicket} step={debit.Step} before=5 after={Remaining(stock)}");
        // Leave only the in-flight effect. A new schedule must never supply a substitute on boot two.
        if (!(await Routines.Remove(a)).Ok || Routines.Inspect(a) != null)
            throw new InvalidOperationException("pending assignment still present");
        var snapshot = await Saves.Request();
        var world = Guid.Parse(Saves.WorldId!);
        Check(snapshot is { Success: true, Reason: SaveReason.Request, Revision: > 0 } &&
            Saves.Status?.DataGeneration == snapshot.Revision && world != Guid.Empty &&
            began.Count == 2 && _run.Mutations == 1 && Remaining(stock) == 4 &&
            !_tasks.Skip(mark).Any(e => e.Invocation == began[1].Invocation && e.To == RoutineTaskState.Completed),
            "pending-saved", $"worker={_run.Worker} job={_run.PendingJob:N} world={world:N} generation={snapshot.Revision}");
    }

    private async Task Replayed()
    {
        var saved = _run!.PendingJob;
        var world = Guid.Parse(Saves.WorldId!);
        Check(_loaded is { Data: DataMatch.Exact or DataMatch.Staged, Revision: > 0, NewWorld: false } &&
            Guid.Parse(_loaded.WorldId!) == world && saved != Guid.Empty && _run.Worker != 0 &&
            _run.Applied == saved && _run.Mutations == 1,
            "restored", $"worker={_run.Worker} job={saved:N} world={world:N} generation={_loaded?.Revision} match={_loaded?.Data}");
        var stock = await Supply(3);
        Task<CostReceipt>? recovered = null;
        var returned = false;
        RoutineStation Station() => new()
        {
            Spots = [Base],
            Work = async job =>
            {
                RequireOwner();
                (job.Replay ? _replays : _jobs).Add(job);
                if (!job.Replay || job.Id != saved || job.NpcId != _run.Worker || job.Invocation != 0)
                    return RoutineJobOutcome.Failed;
                recovered = ItemCosts.Take(stock, 1, job.Id);
                var original = await recovered;
                RequireOwner();
                if (!Paid(original, saved, stock.ExpectedItem)) return RoutineJobOutcome.Failed;
                Apply(job.Id);
                returned = true;
                return RoutineJobOutcome.Done;
            },
        };
        Routines.DefineStation("kiln", Station());
        Check(await Until(() => recovered is { IsCompleted: true }, 60) && _replays.Single() is { Replay: true, Invocation: 0, Spot: 0, Station: "kiln" } j &&
            j.Id == saved && j.NpcId == _run.Worker, "replay",
            $"worker={_run.Worker} job={saved:N} invocation={_replays.FirstOrDefault()?.Invocation}");
        var receipt = await recovered!;
        await Steps(60);
        Routines.DefineStation("kiln", Station());
        await Steps(60);
        Check(returned && Paid(receipt, saved, stock.ExpectedItem) && receipt.NativeTicket == _run.Ticket && receipt.Step == _run.PaidStep &&
            Remaining(stock) == 3 && _costs.All(e => e.Receipt.RequestId != saved), "receipt",
            $"job={receipt.RequestId:N} owner={Me} ticket={receipt.NativeTicket} step={receipt.Step} before=3 after={Remaining(stock)}");
        Check(_replays.Count == 1 && _jobs.Count == 0 && _run.Mutations == 1 && _run.Applied == saved, "replay-once",
            $"replays={_replays.Count} new={_jobs.Count} mutations={_run.Mutations}");
        Check(Routines.RemoveStation("kiln"), "cleanup");
    }
}
