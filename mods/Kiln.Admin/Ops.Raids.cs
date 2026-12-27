// SPDX-License-Identifier: MIT
// Enemy group templates and raids (KAP groups_*, raids_*, raid_launch, raid_stop, topic "raids"). A group is a list
// of lines {what, count, level?, health?, damage?, loot}; a raid sends a group at a target (one of Kiln.Admin's zones
// by name, or a place), now ("Launch now") or on a schedule (off by default; any nonnegative interval, optionally only
// while a player is inside the target; a nonnegative warning delay before). A running raid's creatures go for the
// nearest player in the target (the game's threat event) and the raid ends when they are all dead, or after 15 minutes
// (whatever is left is taken away). Creatures are Transient and DespawnOnUnload, as the spawners'. The rules live in
// RaidEngine over ICreatureHost (managed/tests/Kiln.Admin.Tests/RaidTests.cs).
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kiln.Admin;

/// <summary>One line of a group: <c>{what, count from 1, level?, health?, damage?, loot: "game" | "none" | labels}</c>.</summary>
internal sealed record GroupLine(string What, int Count, int? Level, double? Health, double? Damage, string Loot)
{
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int CountMax = 20;

    public static GroupLine Parse(JsonObject o) => new(CreatureOrders.What(o), CreatureDataFile.Int(o, "count", 1, int.MaxValue, 1),
        CreatureOrders.Level(o), CreatureOrders.Health(o),
        CreatureOrders.Damage(o), CreatureOrders.Loot(o));

    public JsonObject ToJson() => new()
    {
        ["what"] = What, ["count"] = Count, ["level"] = Level, ["health"] = Health, ["damage"] = Damage, ["loot"] = Loot,
    };
}

/// <summary>A named group template (one or more lines).</summary>
internal sealed record GroupSpec(string Name, IReadOnlyList<GroupLine> Lines)
{
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int Max = 32;
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int LinesMax = 16;
    public long Size => Lines.Sum(l => (long)l.Count);

    public static GroupSpec Parse(JsonObject o)
    {
        var name = CreatureDataFile.Name(CreatureDataFile.OptString(o, "name"));
        if (o["lines"] is not JsonArray a || a.Count < 1) throw new AdminError("lines: at least 1");
        var lines = new List<GroupLine>();
        foreach (var n in a)
        {
            if (n is not JsonObject lo) throw new AdminError("each line is {what, count, level?, health?, damage?, loot?}");
            try
            {
                lines.Add(GroupLine.Parse(lo));
            }
            catch (AdminError e)
            {
                throw new AdminError($"line {lines.Count + 1}: {e.Message}");
            }
        }
        return new GroupSpec(name, lines);
    }

    public JsonObject ToJson() => new() { ["name"] = Name, ["lines"] = new JsonArray([.. Lines.Select(l => (JsonNode)l.ToJson())]), ["size"] = Size };
}

/// <summary>A raid as kept and as <c>raids_set</c> takes it.</summary>
internal sealed partial record RaidSpec
{
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int Max = 64;
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int EveryMin = 15, EveryMax = 1440, WarnMax = 300;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Group { get; init; }
    public string? Zone { get; init; }
    public string? Place { get; init; }
    /// <summary>Null: no schedule (launched by hand only).</summary>
    public int? EveryMinutes { get; init; }
    public bool OnlyWhenOccupied { get; init; } = true;
    public int WarnSeconds { get; init; } = 30;
    public bool Enabled { get; init; } = true;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex IdRule();

    public string Target => Zone is { } z ? $"zone '{z}'" : $"place '{Place}'";

    /// <summary><c>{id?, name, group, zone? | place?, everyMinutes?, onlyWhenOccupied, warnSeconds, enabled}</c>.</summary>
    public static RaidSpec Parse(JsonObject o)
    {
        var id = CreatureDataFile.OptString(o, "id") ?? "r-" + Guid.NewGuid().ToString("N")[..8];
        if (!IdRule().IsMatch(id)) throw new AdminError("id: 1 to 32 of a-z 0-9 -, starting with a letter or digit");
        var (zone, place) = Targets(o);
        return new RaidSpec
        {
            Id = id,
            Name = CreatureDataFile.Name(CreatureDataFile.OptString(o, "name")),
            Group = CreatureDataFile.Name(CreatureDataFile.OptString(o, "group"), "group"),
            Zone = zone,
            Place = place,
            EveryMinutes = CreatureDataFile.OptInt(o, "everyMinutes", 0, int.MaxValue),
            OnlyWhenOccupied = CreatureDataFile.Bool(o, "onlyWhenOccupied", true),
            WarnSeconds = CreatureDataFile.Int(o, "warnSeconds", 0, int.MaxValue, 30),
            Enabled = CreatureDataFile.Bool(o, "enabled", true),
        };
    }

    /// <summary>Exactly one of <c>zone</c> and <c>place</c>.</summary>
    public static (string? Zone, string? Place) Targets(JsonObject o)
    {
        var zone = CreatureDataFile.OptString(o, "zone");
        var place = CreatureDataFile.OptString(o, "place");
        if ((zone is null) == (place is null)) throw new AdminError("give a target: zone (a zone's name) or place (a place's name)");
        return (zone is null ? null : CreatureDataFile.Name(zone, "zone"), place is null ? null : CreatureDataFile.Name(place, "place"));
    }

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["name"] = Name, ["group"] = Group, ["zone"] = Zone, ["place"] = Place, ["everyMinutes"] = EveryMinutes,
        ["onlyWhenOccupied"] = OnlyWhenOccupied, ["warnSeconds"] = WarnSeconds, ["enabled"] = Enabled,
    };
}

/// <summary>Where a raid goes: the centre, the radius that counts as "inside", and its label for messages.</summary>
internal readonly record struct RaidTarget(WorldPosition Center, double Radius, string Label);

/// <summary>The raids' rules (tick thread, one <see cref="Step"/> about every second).</summary>
internal sealed class RaidEngine(ICreatureHost host, CreatureBudget budget, Func<string, GroupSpec?> groupOf,
    Func<string?, string?, RaidTarget?> targetOf, Random? rng = null)
{
    /// <summary>A raid that is not over after this long ends, and its creatures are taken away.</summary>
    public const long MaxRunMs = 15 * 60_000;
    /// <summary>A place's "inside", for raids at a place (a zone has its own radius).</summary>
    public const double PlaceRadius = 64;
    /// <summary>The creatures come within this many metres of the target's centre.</summary>
    public const double SpawnSpread = 8;
    /// <summary>Its creatures go for players this far beyond the target's radius too.</summary>
    public const double ChaseMargin = 48;
    /// <summary>A creature is sent at its nearest player again this often (the player may have moved, or died).</summary>
    public const long RetargetMs = 10_000;
    public const int RecentMax = 10;
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int ActiveMax = 16;
    public const string TagPrefix = "kiln-admin:raid:";

    internal enum Phase { Warning, Spawning, Fighting, Over }

    internal sealed class RunState
    {
        public required string RunId;
        public string? RaidId;
        public required string Name;
        public required GroupSpec Group;
        public required RaidTarget Target;
        public required long StartAt;     // monotonic: the creatures come (after the warning)
        public long StartedUnix;
        public Phase Phase;
        public int LineIndex, UsedInLine;
        public long Remaining;
        public readonly List<(EntityRef Entity, long LastTarget)> Creatures = [];
        public readonly List<Task<EntityRef>> Pending = [];
        public long Total, Failed, Killed;
        public string? EndReason;
        public long EndedUnix;
        public string? Error;
    }

    private sealed class Schedule
    {
        public long NextDue;   // monotonic; 0 = not yet set
        public bool Waiting;   // due, but nobody is inside
    }

    private readonly Dictionary<string, RaidSpec> _raids = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly Dictionary<string, Schedule> _schedules = new(StringComparer.Ordinal);
    private readonly List<RunState> _active = [];
    private readonly List<RunState> _recent = [];
    private readonly Random _rng = rng ?? new Random();
    private int _runCounter;

    public IEnumerable<RaidSpec> Specs => _order.Select(id => _raids[id]);
    public RaidSpec? Get(string id) => _raids.TryGetValue(id, out var r) ? r : null;
    public int Count => _raids.Count;
    public IReadOnlyList<RunState> Active => _active;
    public IReadOnlyList<RunState> Recent => _recent;
    public long Alive => _active.Sum(r => (long)r.Creatures.Count + r.Pending.Count);

    public void Put(RaidSpec spec)
    {
        if (!_raids.ContainsKey(spec.Id))
        {
            _order.Add(spec.Id);
        }
        var old = _raids.GetValueOrDefault(spec.Id);
        _raids[spec.Id] = spec;
        if (old is null || old.EveryMinutes != spec.EveryMinutes || !old.Enabled) _schedules.Remove(spec.Id);  // the schedule starts again from now
    }

    public bool Remove(string id)
    {
        if (!_raids.Remove(id)) return false;
        _order.Remove(id);
        _schedules.Remove(id);
        foreach (var r in _active.Where(r => r.RaidId == id).ToList()) End(r, "removed");
        return true;
    }

    public string? UsingGroup(string group) =>
        Specs.FirstOrDefault(r => string.Equals(r.Group, group, StringComparison.OrdinalIgnoreCase)) is { } r ? $"raid '{r.Name}'" : null;

    public string? UsingPlace(string place) =>
        Specs.FirstOrDefault(r => string.Equals(r.Place, place, StringComparison.OrdinalIgnoreCase)) is { } r ? $"raid '{r.Name}'" : null;

    /// <summary>Starts a raid now (after its warning). A saved raid runs once at a time.</summary>
    public RunState Launch(string? raidId, string name, string group, string? zone, string? place, int warnSeconds)
    {
        if (raidId is not null && _active.Any(r => r.RaidId == raidId)) throw new AdminError($"raid '{name}' is already running");
        var g = groupOf(group) ?? throw new AdminError($"no group named '{group}'");
        var target = targetOf(zone, place) ?? throw new AdminError(zone is not null ? $"no zone named '{zone}'" : $"no place named '{place}'");
        var now = host.NowMs;
        var run = new RunState
        {
            RunId = $"run-{++_runCounter}", RaidId = raidId, Name = name, Group = g, Target = target,
            StartAt = now + warnSeconds * 1000L, StartedUnix = host.UnixMs + warnSeconds * 1000L,
            Phase = warnSeconds > 0 ? Phase.Warning : Phase.Spawning,
        };
        run.Total = run.Remaining = g.Size;
        _active.Add(run);
        if (warnSeconds > 0) Say($"{name}: enemies are coming to {target.Label} in {warnSeconds} seconds.");
        return run;
    }

    /// <summary>Ends a run (by run id) or every run of a raid (by raid id); null: every run.</summary>
    public int Stop(string? id)
    {
        var hit = _active.Where(r => id is null || r.RunId == id || r.RaidId == id).ToList();
        foreach (var r in hit) End(r, "stopped");
        return hit.Count;
    }

    /// <summary>Every raid ends and its creatures go (unload).</summary>
    public void StopAll()
    {
        foreach (var r in _active.ToList()) End(r, "unload");
    }

    public void Step(IReadOnlyList<PlayerSpot> activators)
    {
        var now = host.NowMs;
        RunSchedules(activators, now);
        foreach (var run in _active.ToList()) StepRun(run, activators, now);
    }

    private void RunSchedules(IReadOnlyList<PlayerSpot> activators, long now)
    {
        foreach (var id in _order)
        {
            var spec = _raids[id];
            if (!spec.Enabled || spec.EveryMinutes is not { } every)
            {
                _schedules.Remove(id);
                continue;
            }
            if (!_schedules.TryGetValue(id, out var sch)) _schedules[id] = sch = new Schedule();
            if (sch.NextDue == 0) sch.NextDue = now + every * 60_000L;
            if (now < sch.NextDue || _active.Any(r => r.RaidId == id)) continue;
            var target = targetOf(spec.Zone, spec.Place);
            if (target is null || groupOf(spec.Group) is null)
            {
                sch.NextDue = now + every * 60_000L;  // logged by the op that lists it; try at the next time
                continue;
            }
            if (spec.OnlyWhenOccupied && !Inside(target.Value, activators, 0))
            {
                sch.Waiting = true;
                continue;
            }
            sch.Waiting = false;
            sch.NextDue = now + every * 60_000L;
            try
            {
                Launch(spec.Id, spec.Name, spec.Group, spec.Zone, spec.Place, spec.WarnSeconds);
            }
            catch (AdminError)
            {
                // too many at once: the next time
            }
        }
    }

    private static bool Inside(RaidTarget t, IReadOnlyList<PlayerSpot> activators, double margin)
    {
        var r2 = (t.Radius + margin) * (t.Radius + margin);
        return activators.Any(a => CreatureOrders.Distance2(a.Position, t.Center) <= r2);
    }

    private void StepRun(RunState run, IReadOnlyList<PlayerSpot> activators, long now)
    {
        // spawns that landed
        for (var i = run.Pending.Count - 1; i >= 0; i--)
        {
            var t = run.Pending[i];
            if (!t.IsCompleted) continue;
            run.Pending.RemoveAt(i);
            if (t.IsCompletedSuccessfully && !t.Result.IsNone)
            {
                run.Creatures.Add((t.Result, 0));
                continue;
            }
            budget.Alive = Math.Max(0, budget.Alive - 1);
            run.Failed++;
            run.Error = "spawn refused: " + (t.Exception?.GetBaseException().Message ?? "no creature");
        }
        if (run.Phase == Phase.Warning && now >= run.StartAt) run.Phase = Phase.Spawning;
        // the dead and the gone
        for (var i = run.Creatures.Count - 1; i >= 0; i--)
        {
            if (AliveSafe(run.Creatures[i].Entity)) continue;
            run.Creatures.RemoveAt(i);
            run.Killed++;
            budget.Alive = Math.Max(0, budget.Alive - 1);
        }
        if (run.Phase == Phase.Spawning)
        {
            while (run.Remaining > 0 && budget.CanSpawn)
            {
                var line = run.Group.Lines[run.LineIndex];
                if (++run.UsedInLine == line.Count) { run.UsedInLine = 0; run.LineIndex++; }
                run.Remaining--;
                var order = new CreatureOrder(line.What, CreatureOrders.Around(run.Target.Center, Math.Min(SpawnSpread, run.Target.Radius), _rng),
                    line.Level, line.Health, line.Damage, line.Loot, TagPrefix + (run.RaidId ?? run.RunId), Transient: true, DespawnOnUnload: true);
                budget.SpawnedThisPass++;
                budget.Alive++;
                Task<EntityRef> t;
                try
                {
                    t = host.SpawnCreature(order);
                }
                catch (Exception e)
                {
                    t = Task.FromException<EntityRef>(e);
                }
                if (t.IsCompletedSuccessfully && !t.Result.IsNone) run.Creatures.Add((t.Result, 0));
                else if (t.IsCompleted)
                {
                    budget.Alive = Math.Max(0, budget.Alive - 1);
                    run.Failed++;
                    run.Error = "spawn refused: " + (t.Exception?.GetBaseException().Message ?? "no creature");
                }
                else run.Pending.Add(t);
            }
            if (run.Remaining == 0 && run.Pending.Count == 0) run.Phase = Phase.Fighting;
        }
        // send them at the nearest player in (or near) the target
        if (run.Phase is Phase.Spawning or Phase.Fighting && run.Creatures.Count > 0)
        {
            var r2 = (run.Target.Radius + ChaseMargin) * (run.Target.Radius + ChaseMargin);
            var near = activators.Where(a => CreatureOrders.Distance2(a.Position, run.Target.Center) <= r2).ToList();
            if (near.Count > 0)
                for (var i = 0; i < run.Creatures.Count; i++)
                {
                    var (e, last) = run.Creatures[i];
                    if (last != 0 && now - last < RetargetMs) continue;
                    var at = Nearest(near, run.Target.Center);
                    try
                    {
                        host.Attack(e, at.Entity);
                    }
                    catch (Exception)
                    {
                        // no AI commands on this build: the creatures fight whoever they notice
                    }
                    run.Creatures[i] = (e, now);
                }
        }
        if (run.Phase == Phase.Fighting && run.Creatures.Count == 0) End(run, run.Total > run.Failed ? "all dead" : "nothing spawned");
        else if (run.Phase != Phase.Warning && now - run.StartAt >= MaxRunMs) End(run, "time");
    }

    private static PlayerSpot Nearest(List<PlayerSpot> near, WorldPosition center) =>
        near.MinBy(a => CreatureOrders.Distance2(a.Position, center));

    private bool AliveSafe(EntityRef e)
    {
        try
        {
            return host.Alive(e);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void End(RunState run, string reason)
    {
        foreach (var (e, _) in run.Creatures)
        {
            try
            {
                host.Destroy(e);
            }
            catch (Exception)
            {
            }
            budget.Alive = Math.Max(0, budget.Alive - 1);
        }
        run.Creatures.Clear();
        // spawns still on the way: taken away when they land (DespawnOnUnload covers an unload in between)
        foreach (var t in run.Pending) _ = t.ContinueWith(x =>
        {
            if (x.IsCompletedSuccessfully && !x.Result.IsNone) Ops.TickScheduler?.Post(() => { try { host.Destroy(x.Result); } catch (Exception) { } });
        }, TaskScheduler.Default);
        budget.Alive = Math.Max(0, budget.Alive - run.Pending.Count);
        run.Pending.Clear();
        run.Remaining = 0;
        run.Phase = Phase.Over;
        run.EndReason = reason;
        run.EndedUnix = host.UnixMs;
        _active.Remove(run);
        _recent.Insert(0, run);
        if (_recent.Count > RecentMax) _recent.RemoveAt(_recent.Count - 1);
        if (reason is "all dead") Say($"{run.Name}: the raid on {run.Target.Label} is over.");
    }

    private void Say(string text)
    {
        try
        {
            host.Broadcast(text);
        }
        catch (Exception)
        {
            // no chat on this build
        }
    }

    /// <summary>The monotonic time a scheduled raid is due (null: no schedule), and whether it waits for a player.</summary>
    public (long? DueUnix, bool Waiting) ScheduleOf(string id)
    {
        if (!_schedules.TryGetValue(id, out var s) || s.NextDue == 0) return (null, false);
        return (host.UnixMs + (s.NextDue - host.NowMs), s.Waiting);
    }

    public JsonObject RunJson(RunState r) => new()
    {
        ["run"] = r.RunId, ["raid"] = r.RaidId, ["name"] = r.Name, ["group"] = r.Group.Name, ["target"] = r.Target.Label,
        ["pos"] = Ops.Pos(r.Target.Center), ["phase"] = r.Phase.ToString().ToLowerInvariant(),
        ["startsAt"] = r.StartedUnix, ["endsAt"] = r.StartedUnix + MaxRunMs,
        ["alive"] = r.Creatures.Count, ["pending"] = r.Pending.Count + r.Remaining, ["total"] = r.Total, ["killed"] = r.Killed,
        ["failed"] = r.Failed, ["error"] = r.Error, ["endReason"] = r.EndReason, ["endedAt"] = r.Phase == Phase.Over ? r.EndedUnix : null,
    };
}

/// <summary>The groups (<c>groups.json</c>) and raids (<c>raids.json</c>) kept in kiln/data/kiln-admin, over the engine.</summary>
internal sealed class RaidStore(string dir, RaidEngine engine)
{
    private readonly Dictionary<string, GroupSpec> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _groupOrder = [];
    private string GroupsFile => Path.Combine(dir, "groups.json");
    private string RaidsFile => Path.Combine(dir, "raids.json");

    public RaidEngine Engine => engine;
    public GroupSpec? Group(string name) => _groups.GetValueOrDefault(name);
    public IEnumerable<GroupSpec> Groups => _groupOrder.Select(n => _groups[n]);

    public void Load(Logger log)
    {
        foreach (var o in CreatureDataFile.Read(GroupsFile, "groups", log))
        {
            try
            {
                var g = GroupSpec.Parse(o);
                PutGroup(g);
            }
            catch (AdminError e)
            {
                log.Warn($"{GroupsFile}: a group skipped ({e.Message})");
            }
        }
        foreach (var o in CreatureDataFile.Read(RaidsFile, "raids", log))
        {
            try
            {
                engine.Put(RaidSpec.Parse(o));
            }
            catch (AdminError e)
            {
                log.Warn($"{RaidsFile}: a raid skipped ({e.Message})");
            }
        }
    }

    public GroupSpec SetGroup(JsonObject req)
    {
        var g = GroupSpec.Parse(req);
        var (groups, order) = (new Dictionary<string, GroupSpec>(_groups, _groups.Comparer), _groupOrder.ToList());
        PutGroup(g);
        SaveGroupsOrUndo(groups, order);
        return g;
    }

    public GroupSpec RemoveGroup(string? name)
    {
        var g = (name is null ? null : Group(name.Trim())) ?? throw new AdminError($"no group named '{name}'");
        if (engine.UsingGroup(g.Name) is { } user) throw new AdminError($"group '{g.Name}' is used by {user}");
        var (groups, order) = (new Dictionary<string, GroupSpec>(_groups, _groups.Comparer), _groupOrder.ToList());
        _groups.Remove(g.Name);
        _groupOrder.RemoveAll(n => string.Equals(n, g.Name, StringComparison.OrdinalIgnoreCase));
        SaveGroupsOrUndo(groups, order);
        return g;
    }

    // a group that can't be kept is not changed now either (the reply says the op failed)
    private void SaveGroupsOrUndo(Dictionary<string, GroupSpec> groups, List<string> order)
    {
        try
        {
            SaveGroups();
        }
        catch
        {
            _groups.Clear();
            foreach (var (k, v) in groups) _groups[k] = v;
            _groupOrder.Clear();
            _groupOrder.AddRange(order);
            throw;
        }
    }

    private void PutGroup(GroupSpec g)
    {
        var i = _groupOrder.FindIndex(n => string.Equals(n, g.Name, StringComparison.OrdinalIgnoreCase));
        if (i >= 0)
        {
            _groups.Remove(_groupOrder[i]);
            _groupOrder[i] = g.Name;
        }
        else _groupOrder.Add(g.Name);
        _groups[g.Name] = g;
    }

    public RaidSpec SetRaid(JsonObject req, Func<string?, string?, bool> targetExists)
    {
        var r = RaidSpec.Parse(req);
        if (Group(r.Group) is null) throw new AdminError($"no group named '{r.Group}'");
        if (!targetExists(r.Zone, r.Place)) throw new AdminError(r.Zone is not null ? $"no zone named '{r.Zone}'" : $"no place named '{r.Place}'");
        // saved first: a raid that can't be kept is never scheduled
        WriteRaids(CreatureDataFile.With(engine.Specs, r, null, x => x.Id));
        engine.Put(r);
        return r;
    }

    public RaidSpec RemoveRaid(string? id)
    {
        var r = (id is null ? null : engine.Get(id)) ?? throw new AdminError($"no raid '{id}'");
        WriteRaids(CreatureDataFile.With(engine.Specs, null, r.Id, x => x.Id));
        engine.Remove(r.Id);
        return r;
    }

    private void SaveGroups() => CreatureDataFile.Write(GroupsFile, "groups", [.. Groups.Select(g =>
    {
        var o = g.ToJson();
        o.Remove("size");
        return (JsonNode)o;
    })]);

    private void WriteRaids(IEnumerable<RaidSpec> raids) => CreatureDataFile.Write(RaidsFile, "raids", [.. raids.Select(r => (JsonNode)r.ToJson())]);

    public JsonArray GroupsJson() => [.. Groups.Select(g => (JsonNode)g.ToJson())];

    /// <summary><c>raids_list</c>: the raids (each with its schedule's next time and whether it waits for a player),
    /// the running raids and the last ones that ended.</summary>
    public JsonObject RaidsJson()
    {
        var raids = new JsonArray();
        foreach (var r in engine.Specs)
        {
            var o = r.ToJson();
            var (due, waiting) = engine.ScheduleOf(r.Id);
            o["nextAt"] = due;
            o["waiting"] = waiting;
            o["running"] = engine.Active.FirstOrDefault(a => a.RaidId == r.Id)?.RunId;
            raids.Add(o);
        }
        return new JsonObject
        {
            ["raids"] = raids,
            ["active"] = new JsonArray([.. engine.Active.Select(a => (JsonNode)engine.RunJson(a))]),
            ["recent"] = new JsonArray([.. engine.Recent.Select(a => (JsonNode)engine.RunJson(a))]),
        };
    }

    /// <summary>The <c>raids</c> topic's data.</summary>
    public JsonObject StatusJson(long unixMs) => new()
    {
        ["at"] = unixMs,
        ["alive"] = engine.Alive,
        ["active"] = new JsonArray([.. engine.Active.Select(a => (JsonNode)engine.RunJson(a))]),
    };
}

internal static partial class Ops
{
    internal static RaidStore? Raids { get; private set; }

    /// <summary>A raid's target: one of Kiln.Admin's zones (Ops.Gameplay.cs) by name, or a place.</summary>
    internal static RaidTarget? RaidTargetOf(string? zone, string? place)
    {
        if (zone is not null)
            return AdminZones.TryGetValue(zone, out var z)
                ? new RaidTarget(new WorldPosition(z.Saved.X, z.Saved.Y, z.Saved.Z), z.Saved.Radius, $"zone '{z.Saved.Name}'")
                : null;
        return place is not null && Places?.Get(place) is { } p ? new RaidTarget(p.Position, RaidEngine.PlaceRadius, $"place '{p.Name}'") : null;
    }

    private static void RegisterRaids(Bridge bridge, Logger log, ICreatureHost host, CreatureBudget budget)
    {
        RaidStore? self = null;
        var engine = new RaidEngine(host, budget, g => self?.Group(g), RaidTargetOf);
        var store = self = new RaidStore(DataDirectory, engine);
        store.Load(log);
        Raids = store;
        _raidUsingPlace = engine.UsingPlace;
        bridge.Register("groups_list", _ => store.GroupsJson());
        // {name, lines: [{what, count, level?, health?, damage?, loot: "game" | "none" | labels}]}
        bridge.Register("groups_set", req =>
        {
            var g = store.SetGroup(req);
            log.Info($"kiln-admin: group '{g.Name}' set: {g.Lines.Count} line(s), {g.Size} creature(s)");
            return store.GroupsJson();
        });
        bridge.Register("groups_remove", req =>
        {
            var g = store.RemoveGroup(Str(req, "name"));
            log.Info($"kiln-admin: group '{g.Name}' removed");
            return store.GroupsJson();
        });
        bridge.Register("raids_list", _ => store.RaidsJson());
        // {id?, name, group, zone? | place?, everyMinutes?, onlyWhenOccupied, warnSeconds, enabled}
        bridge.Register("raids_set", req =>
        {
            var r = store.SetRaid(req, (z, p) => RaidTargetOf(z, p) is not null);
            log.Info($"kiln-admin: raid {r.Id} '{r.Name}' set: group '{r.Group}' at {r.Target}, " +
                (r.EveryMinutes is { } m ? $"every {m} min{(r.OnlyWhenOccupied ? " while someone is there" : "")}" : "no schedule") +
                $", warning {r.WarnSeconds} s, {(r.Enabled ? "on" : "off")}");
            var list = store.RaidsJson();
            if (CalmRaidWarning(r.Zone) is { } warn)
            {
                log.Warn("kiln-admin: raid " + r.Id + ": " + warn);
                list["warning"] = warn;
            }
            return list;
        });
        bridge.Register("raids_remove", req =>
        {
            var r = store.RemoveRaid(Str(req, "id"));
            log.Info($"kiln-admin: raid {r.Id} '{r.Name}' removed");
            return store.RaidsJson();
        });
        // {id, warnSeconds?} (a saved raid) | {group, zone | place, warnSeconds?, name?}
        bridge.Register("raid_launch", req =>
        {
            var warnOverride = CreatureDataFile.OptInt(req, "warnSeconds", 0, int.MaxValue);
            RaidEngine.RunState run;
            if (Str(req, "id") is { } id)
            {
                var r = engine.Get(id) ?? throw new AdminError($"no raid '{id}'");
                run = engine.Launch(r.Id, r.Name, r.Group, r.Zone, r.Place, warnOverride ?? r.WarnSeconds);
            }
            else
            {
                var group = CreatureDataFile.Name(CreatureDataFile.OptString(req, "group"), "group");
                var (zone, place) = RaidSpec.Targets(req);
                var name = CreatureDataFile.OptString(req, "name") is { } n ? CreatureDataFile.Name(n) : group;
                run = engine.Launch(null, name, group, zone, place, warnOverride ?? 0);
            }
            log.Info($"kiln-admin: raid {run.RunId} '{run.Name}' launched: {run.Total} creature(s) of group '{run.Group.Name}' at {run.Target.Label}");
            return engine.RunJson(run);
        });
        // {id?}: a run id or a raid id; {} every running raid
        bridge.Register("raid_stop", req =>
        {
            var id = Str(req, "id");
            var n = engine.Stop(id);
            if (id is not null && n == 0) throw new AdminError($"no running raid '{id}'");
            log.Info($"kiln-admin: {n} raid(s) stopped{(id is null ? "" : " (" + id + ")")}");
            return store.RaidsJson();
        });
    }
}
