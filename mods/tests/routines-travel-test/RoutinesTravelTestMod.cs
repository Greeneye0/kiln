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
}

public sealed class RoutinesTravelTestMod : Mod
{
    private const string Me = "routines-travel-test", BotName = "Travel Bot";
    private const double Radius = 4, Height = 2;
    private static readonly WorldPosition Base = new(3870, 834, 1470);  // the lab save's base (routines-test's villagers)

    private BlockHandle<RoutineBlock> _go = null!, _work = null!, _slow = null!;
    private readonly List<RoutineTaskChangedEvent> _tasks = [];
    private readonly List<RoutineAssignmentChangedEvent> _assignments = [];
    private readonly List<RoutineJob> _jobs = [];
    private readonly List<RoutineJob> _replays = [];
    private readonly Dictionary<uint, Villager> _actors = [];
    private readonly Dictionary<uint, EntityRef> _lives = [];
    private readonly Dictionary<RoutineTaskChangedEvent, (WorldPosition Feet, WorldPosition Bot, byte Count)> _arrivals = [];
    private readonly Dictionary<(uint Npc, ulong Invocation), int> _effects = [];
    private readonly Dictionary<uint, ulong> _working = [];
    private bool _together;
    private ulong _goRevision;
    private TravelTestRun? _run;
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
        if (!_lives.TryGetValue(v.NpcId, out var life) || life.IsNone || EntityRef.Of(v.Entity) != life ||
            Villagers.Of(v.Entity)?.NpcId != v.NpcId || World.Position(v.Entity) is not { } p)
            throw new InvalidOperationException($"lost worker {v.NpcId}/{v.Entity}");
        return p;
    }

    private WorldPosition Target() => World.Position(Bot()) ?? throw new InvalidOperationException("lost bot position");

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
                current.Invocation == x.Value)) _together = true;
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
            Windows = [new RoutineWindow(0, 0, new GoToTask("spot", Radius, Height), AllDay: true)],
            Fallback = new IdleTask(),
        });
        _work = Blocks.Define("work", new RoutineBlock
        {
            Windows = [new RoutineWindow(0, 0, new JobTask("bench", Radius, Height, 5), AllDay: true)],
            Fallback = new IdleTask(),
        });
        _slow = Blocks.Define("slow", new RoutineBlock
        {
            Windows = [new RoutineWindow(0, 0, new JobTask("kiln", Radius, Height, 1), AllDay: true)],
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
        Check(_run.Run is 1 or 2 && Capabilities.Is("routines.anchors") && Capabilities.Is("routines.jobs"), "capabilities");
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
        await Steps(60);
        var actor = Villagers.Of(e) ?? throw new InvalidOperationException($"no villager for {template} ({e})");
        _actors.Add(actor.NpcId, actor);
        _lives.Add(actor.NpcId, EntityRef.Of(e));
        Info($"{template} {e} npc={actor.NpcId} at {Feet(actor)}");
        return actor;
    }

    private static WorldPosition Ground(WorldPosition p) =>
        Queries.GroundBelow(p with { Y = p.Y + 3 }, 15).Hit?.Position ??
            throw new InvalidOperationException($"no voxel floor for {p}");

    private IEnumerable<RoutineTaskChangedEvent> Go(Villager v, int from) =>
        _tasks.Skip(from).Where(e => e.NpcId == v.NpcId && e.Key == Me + ":go" && e.Revision == _goRevision &&
            e.Task is GoToTask { Anchor: "spot" } && e.Invocation != 0);

    private static bool Within(WorldPosition a, WorldPosition b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z) <= Radius * Radius && Math.Abs(a.Y - b.Y) <= Height;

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
            $"npc={v.NpcId} task={done!.Invocation} before={start.Feet} after={at.Feet} target={at.Bot} counter={at.Count}");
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
        Check(t.Moved && Within(Feet(a), far) && Counter(a) != count, "teleport-landed");
        Check(await Until(() => Go(a, mark).Any(e => e.Invocation == walk!.Invocation &&
            e.To is RoutineTaskState.Suspended or RoutineTaskState.Refused && e.Reason is "Teleported" or "HomeReturn"), 30),
            "teleport-refused");
        Check(await Until(() => Go(a, mark).Any(e => e.Invocation != walk!.Invocation && e.To == RoutineTaskState.Refused &&
            e.Reason == "Teleported"), 90) && Go(a, mark).All(e => e.To != RoutineTaskState.Completed), "teleport-retry");
        var start = Before(a);
        Routines.SetPlace(a, "spot", bot);
        await Arrival(a, start, bot, "walk-back");
    }

    private async Task TargetGone(Villager a)
    {
        var mark = _tasks.Count;
        var old = EntityRef.Of(Bot());
        LabBots.Leave(_bot);
        Check(await Until(() => LabBots.Info(_bot) is null or { Ended: true }, 90), "left");
        Check(await JoinBot() && await MoveBot(Base with { X = Base.X + 14, Y = Base.Y + 2 }) &&
            EntityRef.Of(Bot()) != old, "rejoined");
        Check(await Until(() => Go(a, mark).Any(e => e.Reason == "TargetGone"), 90) &&
            Go(a, mark).All(e => e.To != RoutineTaskState.Completed), "gone");
    }

    private async Task Workers(Villager a, Villager b)
    {
        var p = Target();
        WorldPosition[] spots = [Ground(p with { X = p.X + 5 }), Ground(p with { X = p.X - 5 })];
        var mark = _tasks.Count;
        var counters = _actors.ToDictionary(x => x.Key, x => Counter(x.Value));
        Routines.DefineStation("bench", new RoutineStation
        {
            Spots = spots,
            Work = job =>
            {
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
            _jobs.GroupBy(j => j.NpcId).All(g => g.Select(j => j.Spot).Distinct().Count() == 1), "simultaneous");
        Check(_jobs.Count == _effects.Count && _jobs.Select(j => j.Id).Distinct().Count() == _jobs.Count &&
            completed.Select(e => (e.NpcId, e.Invocation)).ToHashSet().SetEquals(_effects.Keys) &&
            completed.All(e => _effects[(e.NpcId, e.Invocation)] <= _tasks.IndexOf(e) &&
                _tasks.Take(_effects[(e.NpcId, e.Invocation)]).Skip(mark).Count(w => Bench(w) && w.NpcId == e.NpcId &&
                    w.Invocation == e.Invocation && w.To == RoutineTaskState.Working) == 1), "effects-once");
        Check((await Routines.Remove(b)).Ok && (await Routines.Remove(a)).Ok && Routines.RemoveStation("bench") &&
            _jobs.Count == completed.Count, "released");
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
        var never = new TaskCompletionSource<RoutineJobOutcome>();
        var began = new List<RoutineJob>();
        var mark = _tasks.Count;
        Routines.DefineStation("kiln", new RoutineStation
        {
            Spots = [spot],
            Work = job =>
            {
                began.Add(job);
                if (job.Replay || job.Spot != 0 || job.NpcId != a.NpcId || !Within(Feet(a), spot)) return never.Task;
                _run!.PendingJob = job.Id;
                _run.Worker = job.NpcId;
                Apply(job.Id);
                return never.Task;
            },
        });
        var r = await Routines.Assign(a, _slow);
        Check(r.Ok, "pending-assigned");
        Check(await Until(() => began.Count > 0, 240) && _run!.PendingJob != Guid.Empty &&
            _tasks.Skip(mark).Any(e => e.NpcId == a.NpcId && e.Key == Me + ":slow" && e.Revision == r.Revision &&
                e.Invocation == began[0].Invocation && e.To == RoutineTaskState.Working), "pending-started");
        // Leave only the in-flight effect. A new schedule must never supply a substitute on boot two.
        Check((await Routines.Remove(a)).Ok && began.Count == 1 && _run!.Mutations == 1 &&
            !_tasks.Skip(mark).Any(e => e.Invocation == began[0].Invocation && e.To == RoutineTaskState.Completed),
            "pending-saved", $"worker={_run!.Worker} job={_run.PendingJob:N}");
    }

    private async Task Replayed()
    {
        var saved = _run!.PendingJob;
        Check(saved != Guid.Empty && _run.Worker != 0 && _run.Applied == saved && _run.Mutations == 1,
            "restored", $"worker={_run.Worker} job={saved:N}");
        RoutineStation Station() => new()
        {
            Spots = [Base],
            Work = job =>
            {
                (job.Replay ? _replays : _jobs).Add(job);
                Apply(job.Id);
                return Task.FromResult(RoutineJobOutcome.Done);
            },
        };
        Routines.DefineStation("kiln", Station());
        Check(await Until(() => _replays.Count > 0, 60) && _replays.Single() is { Replay: true, Invocation: 0, Spot: 0, Station: "kiln" } j &&
            j.Id == saved && j.NpcId == _run.Worker, "replay");
        await Steps(60);
        Routines.DefineStation("kiln", Station());
        await Steps(60);
        Check(_replays.Count == 1 && _jobs.Count == 0 && _run.Mutations == 1 && _run.Applied == saved, "replay-once");
        Check(Routines.RemoveStation("kiln"), "cleanup");
    }
}
