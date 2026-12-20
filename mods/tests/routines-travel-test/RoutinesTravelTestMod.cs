// SPDX-License-Identifier: MIT
// kiln.routines travel and jobs lab test (since 1.0). Prints "routines-travel-test: PASS ..." / "FAIL ..." / "INFO ..."
// lines to kiln.log and "routines-travel-test: RUN<n> DONE pass=<p> fail=<f>"; lab_driver.py restarts the server after
// RUN1 DONE and waits for RUN2 DONE.
//
// A lab bot player (LabBots, this mod's own) stands near the villagers, so the game runs their state machines as it
// does near any player: nothing here forces a decision, moves a villager into place or completes a task. Every arrival
// is kiln.routines' own; at each Completed the test reads the server's position again and fails it unless he stands
// within the window's measure of the place.
//
// Run 1: a goTo place that follows the bot (an arrival); the bot moves (a new arrival); a manual GoTo suspends the
// routine and Resume walks him back; a point 4 m up is never an arrival; a teleport mid-walk ends that walk (Teleported
// or HomeReturn), never completes it; the bot leaves (TargetGone) and joins again; two workers at one two-spot station
// (each effect once, of a task kiln.routines had Working, both at work at once); a job whose effect is still under way
// when the server stops. Run 2, after the driver's restart (a clean stop: its shutdown save): that effect is called once
// more with its id and Replay set, and defining the station again replays nothing.
using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace RoutinesTravelTest;

public sealed class TravelTestRun
{
    public int Run { get; set; }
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
    private readonly HashSet<uint> _working = [];
    private int _mostWorking;
    private TravelTestRun? _run;
    private int _bot;
    private int _pass, _fail;

    private void Info(string s) => Log.Info($"{Me}: INFO {s}");

    private bool Check(bool ok, string what)
    {
        if (ok) _pass++;
        else _fail++;
        Log.Info($"{Me}: {(ok ? "PASS" : "FAIL")} {what}");
        return ok;
    }

    [Subscribe]
    private void OnTask(RoutineTaskChangedEvent e)
    {
        if (e.Teardown) return;
        _tasks.Add(e);
        if (e.Task is JobTask)
        {
            if (e.To == RoutineTaskState.Working) _working.Add(e.NpcId);
            else if (e.From == RoutineTaskState.Working) _working.Remove(e.NpcId);
            _mostWorking = Math.Max(_mostWorking, _working.Count);
        }
        Info($"task event: {e}");
    }

    [Subscribe]
    private void OnAssignment(RoutineAssignmentChangedEvent e)
    {
        if (e.Teardown) return;
        _assignments.Add(e);
        Info($"assignment event: {e}");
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
        catch (Exception e) { Check(false, "threw: " + e); }
        Log.Info($"{Me}: RUN{_run?.Run ?? 0} DONE pass={_pass} fail={_fail}");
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
        Info($"run {_run.Run}; routines.decisions {Capabilities.Is("routines.decisions")}, routines.anchors {Capabilities.Is("routines.anchors")}, " +
             $"routines.jobs {Capabilities.Is("routines.jobs")}, {LabBots.Capability} {Capabilities.Is(LabBots.Capability)}");
        if (!Check(Capabilities.Is("routines.anchors") && Capabilities.Is("routines.jobs"), "routines.anchors and routines.jobs are available on the dedicated server"))
            return;
        if (_run.Run == 2)
        {
            await Replayed();
            return;
        }
        if (_run.Run > 2)
        {
            Info("run 3 or later: nothing to do");
            return;
        }
        if (!Check(Capabilities.Is(LabBots.Capability) && LabBots.Status().Available, $"lab bots can join ({LabBots.Status().Why})")) return;

        var all = await TwoVillagers();
        if (!Check(all.Count >= 2, $"the lab world has two villagers ({all.Count})")) return;
        var (a, b) = (all[0], all[1]);
        if (!Check(await JoinBot(), "the bot player is in the world")) return;
        if (!Check(await MoveBot(Base with { X = Base.X + 14, Y = Base.Y + 2 }), "the bot stands 14 m from the villagers")) return;
        var bot = Bot();
        Info($"bot {bot} at {World.Position(bot)}; villager {a} at {a.Position}, {b} at {b.Position}");

        await Arrives(a, bot);
        await Moves(a, bot);
        await ManualAndResume(a, bot);
        await OtherFloor(a, bot);
        await TeleportMidWalk(a, bot);
        await TargetGone(a);
        await Workers(a, b);
        await PendingEffect(a);
    }

    // The two townsfolk of routines-test, granted and spawned once next to the base (the lab save has none).
    private async Task<List<Villager>> TwoVillagers()
    {
        var all = Villagers.List().OrderBy(v => v.NpcId).ToList();
        if (all.Count >= 2) return all;
        foreach (var (template, dx) in new[] { ("Townsfolk_Male_villager_04_AntonGodwin", 0.0), ("Townsfolk_Male_villager_02_RamoneJones", 4.0) })
        {
            try
            {
                var npc = Knowledge.FindNpc(template);
                if (npc is { Unlocked: not true })
                {
                    await Knowledge.World.Grant(npc.Unlock.Id, Math.Max(1u, npc.Unlock.CompareValue));
                    await Steps(10);
                }
                var e = await Spawn.Entity(template, Base with { X = Base.X + dx }, 90, new SpawnOptions { Flags = SpawnFlags.NoTrack });
                await Steps(30);
                Info($"spawned {template}: {e}");
            }
            catch (Exception ex) { Info($"spawn {template}: {ex.Message}"); }
        }
        await Steps(60);
        return Villagers.List().OrderBy(v => v.NpcId).ToList();
    }

    private int Mark() => _tasks.Count;

    private RoutineTaskChangedEvent? Next(Villager v, int from, Func<RoutineTaskChangedEvent, bool> what) =>
        _tasks.Skip(from).FirstOrDefault(e => e.NpcId == v.NpcId && what(e));

    private static (double Across, double Up) Gap(WorldPosition a, WorldPosition b) =>
        (Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z)), Math.Abs(a.Y - b.Y));

    // A Completed goTo after `from`, and the server's own position at it within the measure of the place.
    private async Task<bool> Arrival(Villager v, int from, Func<WorldPosition?> place, string what, double seconds = 120)
    {
        RoutineTaskChangedEvent? done = null;
        if (!await Until(() => (done = Next(v, from, e => e.Task is GoToTask && e.To == RoutineTaskState.Completed)) != null, seconds))
            return Check(false, $"{what}: no arrival within {seconds} s (last: {_tasks.LastOrDefault(e => e.NpcId == v.NpcId)}; {Routines.Inspect(v)})");
        if (v.Position is not { } p || place() is not { } q) return Check(false, $"{what}: the server has no position for him or the place");
        var (across, up) = Gap(p, q);
        // the place may have moved a little since the arrival was judged (a followed bot): half a metre of slack
        return Check(across <= Radius + 0.5 && up <= Height + 0.5,
            $"{what}: arrival (task {done!.Invocation}) where the server has him: {across:F1} m across, {up:F1} m up of the place (measure {Radius} m, {Height} m)");
    }

    private async Task Arrives(Villager a, EntityId bot)
    {
        var r = await Routines.Assign(a, _go);
        Check(r.Ok, $"goTo plan assigned to {a} ({r.Reason})");
        var from = Mark();
        Routines.SetPlace(a, "spot", bot);
        await Arrival(a, from, () => World.Position(bot), "a place that follows the bot");
        Check(Next(a, from, e => e.Task is GoToTask && e.To == RoutineTaskState.Started) != null, "he got there on a walk the task started (Started before Completed)");
    }

    private async Task Moves(Villager a, EntityId bot)
    {
        var before = World.Position(bot);
        var from = Mark();
        if (!Check(await MoveBot(Base with { X = Base.X + 26, Y = Base.Y + 2, Z = Base.Z + 6 }) &&
                   World.Position(bot) is { } p && before is { } q && p.DistanceTo(q) > 6, "the bot moved 12 m")) return;
        await Arrival(a, from, () => World.Position(bot), "the place moved with the bot");
    }

    private async Task ManualAndResume(Villager a, EntityId bot)
    {
        if (a.Position is not { } p) return;
        var from = _assignments.Count;
        a.GoTo(p with { X = p.X - 3, Z = p.Z + 3 });  // a manual command, as a player's
        Check(await Until(() => _assignments.Skip(from).Any(e => e.After.NpcId == a.NpcId && e.After.Assignment == RoutineAssignmentState.ManualSuspended), 30),
            "a manual GoTo suspends the routine (ManualSuspended)");
        await Steps(150);
        var tasks = Mark();
        var r = await Routines.Resume(a);
        Check(r.Ok, $"Resume ({r.Reason})");
        await Arrival(a, tasks, () => World.Position(bot), "after Resume he walks back to the place");
    }

    private async Task OtherFloor(Villager a, EntityId bot)
    {
        if (World.Position(bot) is not { } p) return;
        var from = Mark();
        Routines.SetPlace(a, "spot", p with { Y = p.Y + 4 });
        RoutineTaskChangedEvent? end = null;
        var ended = await Until(() => (end = Next(a, from, e => e.Task is GoToTask && e.To is RoutineTaskState.Refused or RoutineTaskState.Completed)) != null, 90);
        Info($"a point 4 m up: {end?.ToString() ?? "no end within 90 s"}");
        Check(ended && end!.To == RoutineTaskState.Refused, "a point 4 m above where he can stand is never an arrival (refused, not completed)");
        Check(end?.Reason is "OtherFloor" or "ShortOfPlace", $"its reason names the floor or the walk's end ({end?.Reason})");
        var back = Mark();
        Routines.SetPlace(a, "spot", bot);
        await Arrival(a, back, () => World.Position(bot), "back at the bot after the refusal");
    }

    private async Task TeleportMidWalk(Villager a, EntityId bot)
    {
        if (World.Position(bot) is not { } p) return;
        // a place 20 m on: while he walks there, the engine's teleport puts him within the radius of it
        var far = p with { X = p.X + 20 };
        var from = Mark();
        Routines.SetPlace(a, "spot", far);
        RoutineTaskChangedEvent? walk = null;
        if (!Check(await Until(() => (walk = Next(a, from, e => e.Task is GoToTask && e.To == RoutineTaskState.Started)) != null, 30), "a walk to a place 20 m on started"))
            return;
        await Steps(20);
        var t = await Teleport.To(a.Entity, far with { X = far.X - 1, Y = far.Y + 1 }, new TeleportOptions { FindGround = true });
        Info($"villager teleport: {t}");
        RoutineTaskChangedEvent? end = null;
        await Until(() => (end = _tasks.Skip(from).FirstOrDefault(e => e.NpcId == a.NpcId && e.Invocation == walk!.Invocation &&
                                                                         e.To is RoutineTaskState.Completed or RoutineTaskState.Suspended or RoutineTaskState.Refused)) != null, 30);
        Check(t.Moved && end is { To: RoutineTaskState.Suspended or RoutineTaskState.Refused, Reason: "Teleported" or "HomeReturn" },
            $"the walk a teleport interrupted ends Teleported or HomeReturn, never Completed ({end})");
        var back = Mark();
        Routines.SetPlace(a, "spot", bot);
        await Arrival(a, back, () => World.Position(bot), "back at the bot after the teleport");
    }

    private async Task TargetGone(Villager a)
    {
        var from = Mark();
        LabBots.Leave(_bot);
        Check(await Until(() => Next(a, from, e => e.Reason == "TargetGone") != null, 90), "the bot left: the task says TargetGone");
        Check(await JoinBot() && await MoveBot(Base with { X = Base.X + 14, Y = Base.Y + 2 }), "the bot is back near the villagers");
    }

    private async Task Workers(Villager a, Villager b)
    {
        if (World.Position(Bot()) is not { } p) return;
        Routines.DefineStation("bench", new RoutineStation
        {
            Spots = [p with { X = p.X + 3 }, p with { X = p.X - 3 }],
            Work = job =>
            {
                _jobs.Add(job);
                Info($"effect {job.Id} for 0x{job.NpcId:x8} at spot {job.Spot} (task {job.Invocation}, {_working.Count} at work)");
                return Task.FromResult(RoutineJobOutcome.Done);
            },
        });
        var from = Mark();
        _mostWorking = _working.Count;
        Check((await Routines.Assign(a, _work)).Ok && (await Routines.Assign(b, _work)).Ok, "the job plan assigned to both villagers");
        var done = await Until(() => _jobs.Count(j => j.NpcId == a.NpcId) >= 2 && _jobs.Count(j => j.NpcId == b.NpcId) >= 2, 420);
        Check(done, $"two workers at one station: {_jobs.Count(j => j.NpcId == a.NpcId)} and {_jobs.Count(j => j.NpcId == b.NpcId)} jobs done");
        await Steps(30);
        var working = _tasks.Skip(from).Where(e => e.Task is JobTask && e.To == RoutineTaskState.Working).Select(e => (e.NpcId, e.Invocation)).ToHashSet();
        var completed = _tasks.Skip(from).Where(e => e.Task is JobTask && e.To == RoutineTaskState.Completed).Select(e => (e.NpcId, e.Invocation)).ToList();
        Check(_mostWorking == 2, $"both at work at once ({_mostWorking} at most)");
        Check(_jobs.Select(j => j.Id).Distinct().Count() == _jobs.Count, "every effect has its own job id");
        Check(_jobs.Select(j => (j.NpcId, j.Invocation)).Distinct().Count() == _jobs.Count, "one effect per job task");
        Check(_jobs.All(j => working.Contains((j.NpcId, j.Invocation))), "every effect is of a task kiln.routines had Working");
        Check(completed.Distinct().Count() == completed.Count && completed.All(c => _jobs.Any(j => (j.NpcId, j.Invocation) == c)),
            $"each job completed once, and only after its effect ({completed.Count} completions, {_jobs.Count} effects)");
        Check(_jobs.Select(j => j.Spot).Distinct().Count() == 2, "the two workers held the two spots");
        await Routines.Remove(b);
    }

    private async Task PendingEffect(Villager a)
    {
        if (World.Position(Bot()) is not { } p) return;
        var never = new TaskCompletionSource<RoutineJobOutcome>();
        Routines.DefineStation("kiln", new RoutineStation
        {
            Spots = [p with { X = p.X + 3 }],
            Work = job =>
            {
                _run!.PendingJob = job.Id;
                _run.Worker = job.NpcId;
                Info($"effect begun and left under way: {job.Id}");
                return never.Task;  // under way when the server stops
            },
        });
        Check((await Routines.Assign(a, _slow)).Ok, "the slow job plan assigned");
        Check(await Until(() => _run!.PendingJob != Guid.Empty, 240), "a job's effect began and is under way");
        Info("the driver restarts the server now: its shutdown save holds the job");
    }

    // Run 2: the station defined again; the effect under way at the save is called once more, with its id.
    private async Task Replayed()
    {
        var saved = _run!.PendingJob;
        if (!Check(saved != Guid.Empty, "run 1 left a job whose effect began")) return;
        var spot = Villagers.List().FirstOrDefault(v => v.NpcId == _run.Worker)?.Position ?? Base;
        RoutineStation Station() => new()
        {
            Spots = [spot],
            Work = job =>
            {
                (job.Replay ? _replays : _jobs).Add(job);
                Info($"run 2 effect {job.Id} replay={job.Replay} task {job.Invocation}");
                return Task.FromResult(RoutineJobOutcome.Done);
            },
        };
        Routines.DefineStation("kiln", Station());
        await Until(() => _replays.Count > 0, 60);
        await Steps(60);
        Check(_replays.Count == 1 && _replays[0].Id == saved && _replays[0].NpcId == _run.Worker && _replays[0].Invocation == 0,
            $"the effect under way at the save is called again once, with its id ({_replays.Count} replays: {string.Join(", ", _replays)})");
        Routines.DefineStation("kiln", Station());
        await Steps(60);
        Check(_replays.Count == 1, "the station defined again: no second replay");
        foreach (var v in Villagers.List())
            if (Routines.Inspect(v) is { Owner: Me })
                await Routines.Remove(v);
    }
}
