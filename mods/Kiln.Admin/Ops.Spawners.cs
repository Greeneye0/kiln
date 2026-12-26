// SPDX-License-Identifier: MIT
// Persistent spawners (KAP spawners_*, topic "spawners"): a spawner keeps `count` creatures alive at a spot while a
// player is near, respawns a dead one after its delay, and takes its creatures away 2 minutes after the last player
// left (measured at the radius + 25 %, so walking along the edge does not make them come and go). Its creatures are
// Transient (never in the save) and DespawnOnUnload (a reload of Kiln.Admin leaves none behind); the spawners
// themselves are kept in kiln/data/kiln-admin/spawners.json. The rules live in SpawnerEngine over an ICreatureHost, so
// the unit tests run them without a game (managed/tests/Kiln.Admin.Tests/SpawnerTests.cs).
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kiln.Admin;

/// <summary>Something whose nearness wakes spawners and raids: a player in game (and, with the lab switch, a spawned
/// player character).</summary>
internal readonly record struct PlayerSpot(EntityId Entity, WorldPosition Position);

/// <summary>One creature to spawn: what (a variant id or a template), where, the level / health / damage factors and
/// the loot (<c>game</c>, <c>none</c> or a loot label collection's GUID).</summary>
internal sealed record CreatureOrder(string What, WorldPosition At, int? Level, double? Health, double? Damage, string Loot,
    string Tag, bool Transient, bool DespawnOnUnload);

/// <summary>What the spawner and raid loops need from the game (<see cref="GameCreatureHost"/> on a server; a fake in
/// the unit tests). Tick thread.</summary>
internal interface ICreatureHost
{
    /// <summary>A monotonic clock, milliseconds.</summary>
    long NowMs { get; }

    /// <summary>Unix milliseconds now (for the times the ops answer).</summary>
    long UnixMs { get; }

    IReadOnlyList<PlayerSpot> Activators();

    /// <summary>Spawns one creature; the task may already be complete. A refusal is an exception with the reason.</summary>
    Task<EntityRef> SpawnCreature(CreatureOrder order);

    /// <summary>The creature still exists (the same spawn) and is not dead.</summary>
    bool Alive(EntityRef creature);

    void Destroy(EntityRef creature);

    /// <summary>The game's threat event: the creature goes for <paramref name="target"/>.</summary>
    void Attack(EntityRef creature, EntityId target);

    void Broadcast(string text);

    /// <summary>Once a loop pass, after the spawners and raids: the host's own upkeep (forgotten health factors).</summary>
    void Pass() { }

    /// <summary>Kiln.Admin unloads: what the host holds goes.</summary>
    void Release() { }
}

/// <summary>The pacing budget the spawners and raids share: at most <see cref="PerPass"/> new creatures per loop
/// pass (about a second), without a limit on how many may stay alive.</summary>
internal sealed class CreatureBudget
{
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int Cap = 256;
    public const int PerPass = 16;
    public long Alive;
    public int SpawnedThisPass;

    public bool CanSpawn => SpawnedThisPass < PerPass;

    public void NewPass() => SpawnedThisPass = 0;
}

/// <summary>A spawner as kept and as <c>spawners_set</c> takes it.</summary>
internal sealed partial record SpawnerSpec
{
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int Max = 64;
    [Obsolete("Former Kiln-side limit, no longer enforced.")]
    public const int CountMax = 20;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string What { get; init; }
    /// <summary>A place's name, or null for the position.</summary>
    public string? Place { get; init; }
    public WorldPosition Position { get; init; }
    public int Count { get; init; } = 1;
    public int? Level { get; init; }
    public double? Health { get; init; }
    public double? Damage { get; init; }
    public int RespawnSeconds { get; init; } = 300;
    public double Radius { get; init; } = 128;
    public double Spread { get; init; } = 4;
    public bool Enabled { get; init; } = true;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex IdRule();

    public static string NewId() => "s-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Parses <c>{id?, name, what, place? | x,y,z, count, level?, health?, damage?, respawnSeconds, radius,
    /// spread?, enabled}</c>; missing optional numbers take the defaults (1, 300 s, 128 m, 4 m, enabled).</summary>
    public static SpawnerSpec Parse(JsonObject o, string? id = null)
    {
        id ??= CreatureDataFile.OptString(o, "id") ?? NewId();
        if (!IdRule().IsMatch(id)) throw new AdminError("id: 1 to 32 of a-z 0-9 -, starting with a letter or digit");
        var place = CreatureDataFile.OptString(o, "place");
        return new SpawnerSpec
        {
            Id = id,
            Name = CreatureDataFile.Name(CreatureDataFile.OptString(o, "name")),
            What = CreatureOrders.What(o),
            Place = place is null ? null : CreatureDataFile.Name(place, "place"),
            Position = place is null ? CreatureDataFile.Position(o) : default,
            Count = CreatureDataFile.Int(o, "count", 1, int.MaxValue, 1),
            Level = CreatureOrders.Level(o),
            Health = CreatureOrders.Health(o),
            Damage = CreatureOrders.Damage(o),
            RespawnSeconds = CreatureDataFile.Int(o, "respawnSeconds", 0, int.MaxValue, 300),
            Radius = CreatureDataFile.Range(o, "radius", 0, double.MaxValue, 128),
            Spread = CreatureDataFile.Range(o, "spread", 0, double.MaxValue, 4),
            Enabled = CreatureDataFile.Bool(o, "enabled", true),
        };
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Id, ["name"] = Name, ["what"] = What, ["place"] = Place };
        if (Place is null)
        {
            o["x"] = Position.X;
            o["y"] = Position.Y;
            o["z"] = Position.Z;
        }
        o["count"] = Count;
        o["level"] = Level;
        o["health"] = Health;
        o["damage"] = Damage;
        o["respawnSeconds"] = RespawnSeconds;
        o["radius"] = Radius;
        o["spread"] = Spread;
        o["enabled"] = Enabled;
        return o;
    }

    /// <summary>The parts that make its creatures what they are: a change of these replaces the creatures.</summary>
    public bool SameCreatures(SpawnerSpec o) =>
        What == o.What && Place == o.Place && Position == o.Position && Count == o.Count && Level == o.Level &&
        Health == o.Health && Damage == o.Damage && Spread == o.Spread;
}

/// <summary>The values shared by <c>creature_spawn</c>, spawners and group lines. Kiln puts no ceiling on a creature's
/// level, health or damage (owner 12-04, since 0.2.0-dev.32.17: an admin may make a creature as strong as they like); only
/// values that mean nothing are refused, each with why below.</summary>
internal static class CreatureOrders
{
    /// <summary>The lowest level: the game's Level is at least 1 (its formula and kiln.creatures' level write both lift a
    /// lower one to 1). No upper bound of Kiln's: the game keeps a creature at most at its template's Level_Max (the Level
    /// attribute's formula clamps to it; <c>creature_catalog</c>'s <c>levelMax</c>; docs/re/creatures.md 1.5), and
    /// <see cref="int.MaxValue"/> is only the managed type's (<c>CreatureVariant.Level</c>).</summary>
    public const int LevelMin = 1;

    internal static int Count(JsonObject o) => CreatureDataFile.Int(o, "count", 1, int.MaxValue, 1);

    public static string What(JsonObject o)
    {
        var w = CreatureDataFile.OptString(o, "what") ?? throw new AdminError("what required (a variant id or template name)");
        if (w.Length > 128 || w.Any(char.IsControl)) throw new AdminError("what: up to 128 characters");
        if (CheckWhat?.Invoke(w) is { } problem) throw new AdminError(problem);
        return w;
    }

    /// <summary>On a server: refuses a <c>what</c> that is neither a variant nor a known template (null = fine).</summary>
    public static Func<string, string?>? CheckWhat { get; set; }

    /// <summary>On a server: refuses a health factor where it cannot apply (null = fine; unset while the saved
    /// spawners and groups load, so they stay).</summary>
    public static Func<string?>? CheckHealth { get; set; }

    /// <summary>The level, or null for the template's: a whole number from <see cref="LevelMin"/>.</summary>
    public static int? Level(JsonObject o)
    {
        if (o["level"] is null) return null;
        var d = Ops.Number(o, "level");
        return d >= LevelMin && d <= int.MaxValue && d == Math.Floor(d) ? (int)d : throw new AdminError("level: a whole number, at least 1");
    }

    /// <summary>The health factor: the creature takes 1/h of each hit's damage (GameCreatureHost). 1 (the game's) is
    /// kept as null. Any finite factor above 0: it divides every hit (0 or less means nothing).</summary>
    public static double? Health(JsonObject o)
    {
        var h = One(Factor(o, "health", double.MaxValue));
        if (h is not null && CheckHealth?.Invoke() is { } problem) throw new AdminError(problem);
        return h;
    }

    /// <summary>The damage factor (the variant's <c>DamageFactor</c>, the game's DamageMod_Multiplier): any factor above 0
    /// that a float32 holds (the game's attribute is a float32; 0 or less means nothing). 1 is kept as null. Kiln.Admin
    /// takes it; kiln.creatures (the native creature service) still refuses a multiplier above 1000, so a larger factor
    /// does not take effect until 0.2.0-dev.32.18 removes that cap.</summary>
    public static double? Damage(JsonObject o) => One(Factor(o, "damage", float.MaxValue));

    private static double? Factor(JsonObject o, string key, double max)
    {
        if (o[key] is null) return null;
        var d = Ops.Number(o, key);  // finite, or refused
        return d > 0 && d <= max ? d : throw new AdminError($"{key}: a factor above 0 (1 = the game's)");
    }

    private static double? One(double? d) => d is 1 ? null : d;

    /// <summary><c>"game"</c> (default), <c>"none"</c> or a loot label collection's GUID (lower case, D form).</summary>
    public static string Loot(JsonObject o)
    {
        var l = CreatureDataFile.OptString(o, "loot")?.ToLowerInvariant() ?? "game";
        if (l is "game" or "none") return l;
        return Guid.TryParse(l, out var g) ? g.ToString("D") : throw new AdminError("loot: \"game\", \"none\" or a loot label collection's GUID");
    }

    /// <summary>A point around <paramref name="center"/>, at most <paramref name="spread"/> metres away on the ground plane.</summary>
    public static WorldPosition Around(WorldPosition center, double spread, Random rng)
    {
        if (spread <= 0) return center;
        var a = rng.NextDouble() * Math.PI * 2;
        var r = spread * Math.Sqrt(rng.NextDouble());
        return center with { X = center.X + Math.Cos(a) * r, Z = center.Z + Math.Sin(a) * r };
    }

    public static double Distance2(WorldPosition a, WorldPosition b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz;
    }
}

/// <summary>A spawner's live state, as the ops and the <c>spawners</c> topic report it.</summary>
internal sealed record SpawnerStatus(string Id, int Alive, bool Active, long? NextRespawnAt, string? Error)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["alive"] = Alive, ["active"] = Active, ["nextRespawnAt"] = NextRespawnAt, ["error"] = Error,
    };
}

/// <summary>The spawners' rules (tick thread, one <see cref="Step"/> about every second).</summary>
internal sealed class SpawnerEngine(ICreatureHost host, CreatureBudget budget, Func<string, WorldPosition?> placeAt, Random? rng = null)
{
    /// <summary>The creatures go this long after the last player left <see cref="KeepFactor"/> × the radius.</summary>
    public const long DespawnAfterMs = 120_000;
    public const double KeepFactor = 1.25;
    /// <summary>After a refused spawn the slot waits at least this long before it tries again.</summary>
    public const long RetryMs = 30_000;
    public const string TagPrefix = "kiln-admin:spawner:";

    private sealed class Slot
    {
        public EntityRef Entity;
        public Task<EntityRef>? Pending;
        /// <summary>0: spawn as soon as the spawner is active; else the monotonic time it may spawn again.</summary>
        public long RespawnAt;
        public bool HasCreature => !Entity.IsNone;
    }

    private sealed class Run(SpawnerSpec spec)
    {
        public SpawnerSpec Spec = spec;
        public readonly List<Slot> Slots = [];
        public long LastNear = long.MinValue;
        public bool Active;
        public string? Error;
    }

    private readonly Dictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    /// <summary>Spawns still on the way when their spawner was reset, changed or removed: destroyed when they land.</summary>
    private readonly List<Task<EntityRef>> _orphans = [];
    private readonly Random _rng = rng ?? new Random();

    public int Count => _runs.Count;
    public IEnumerable<SpawnerSpec> Specs => _order.Select(id => _runs[id].Spec);
    public SpawnerSpec? Get(string id) => _runs.TryGetValue(id, out var r) ? r.Spec : null;

    /// <summary>Creatures of every spawner that are alive or on the way.</summary>
    public long Alive => _runs.Values.Sum(r => (long)r.Slots.Count(s => s.HasCreature || s.Pending != null)) + _orphans.Count;

    /// <summary>Adds a spawner or replaces one with the same id. Its creatures stay unless what they are changed (or
    /// it was switched off).</summary>
    public void Put(SpawnerSpec spec)
    {
        if (_runs.TryGetValue(spec.Id, out var run))
        {
            var keep = run.Spec.SameCreatures(spec) && spec.Enabled;
            if (!keep) Clear(run);
            run.Spec = spec;
            run.Error = null;
            return;
        }
        _runs[spec.Id] = new Run(spec);
        _order.Add(spec.Id);
    }

    public bool Remove(string id)
    {
        if (!_runs.Remove(id, out var run)) return false;
        _order.Remove(id);
        Clear(run);
        return true;
    }

    /// <summary>Takes the spawner's creatures away and forgets its timers: it starts over at the next player.</summary>
    public bool Reset(string id)
    {
        if (!_runs.TryGetValue(id, out var run)) return false;
        Clear(run);
        run.Error = null;
        return true;
    }

    /// <summary>Takes every spawner's creatures away (unload).</summary>
    public void Stop()
    {
        foreach (var r in _runs.Values) Clear(r);
    }

    private void Clear(Run run)
    {
        foreach (var s in run.Slots)
        {
            if (s.HasCreature) Kill(s);
            if (s.Pending is { } t) _orphans.Add(t);
        }
        run.Slots.Clear();
        run.LastNear = long.MinValue;
        run.Active = false;
    }

    private void Kill(Slot s)
    {
        try
        {
            host.Destroy(s.Entity);
        }
        catch (Exception)
        {
            // gone already, or the world ended: nothing to take away
        }
        s.Entity = EntityRef.None;
        budget.Alive = Math.Max(0, budget.Alive - 1);
    }

    public WorldPosition? Where(SpawnerSpec s) => s.Place is { } p ? placeAt(p) : s.Position;

    public void Step(IReadOnlyList<PlayerSpot> activators)
    {
        var now = host.NowMs;
        HarvestOrphans();
        foreach (var id in _order)
        {
            var run = _runs[id];
            Harvest(run, now);
            if (!run.Spec.Enabled)
            {
                if (run.Slots.Any(s => s.HasCreature)) Clear(run);
                run.Active = false;
                continue;
            }
            if (Where(run.Spec) is not { } at)
            {
                run.Error = $"place '{run.Spec.Place}' is gone";
                if (run.Slots.Any(s => s.HasCreature)) Clear(run);
                run.Active = false;
                continue;
            }
            if (run.Error?.StartsWith("place ", StringComparison.Ordinal) == true) run.Error = null;
            var r2 = run.Spec.Radius * run.Spec.Radius;
            var keep2 = r2 * KeepFactor * KeepFactor;
            var near = false;
            var keep = false;
            foreach (var a in activators)
            {
                var d2 = CreatureOrders.Distance2(a.Position, at);
                if (d2 <= keep2) keep = true;
                if (d2 <= r2)
                {
                    near = true;
                    break;
                }
            }
            if (keep) run.LastNear = now;
            run.Active = near;
            // the dead and the gone: their slot waits for the respawn delay
            foreach (var s in run.Slots)
            {
                if (!s.HasCreature || IsAlive(s)) continue;
                s.Entity = EntityRef.None;
                budget.Alive = Math.Max(0, budget.Alive - 1);
                s.RespawnAt = now + run.Spec.RespawnSeconds * 1000L;
            }
            if (near)
            {
                foreach (var s in run.Slots)
                {
                    if (s.HasCreature || s.Pending != null || (s.RespawnAt != 0 && now < s.RespawnAt)) continue;
                    if (!budget.CanSpawn) break;
                    SpawnInto(run, s, at, now);
                }
                while (budget.CanSpawn && run.Slots.Count < run.Spec.Count)
                {
                    var slot = new Slot();
                    run.Slots.Add(slot);
                    SpawnInto(run, slot, at, now);
                }
            }
            else if (!keep && run.LastNear != long.MinValue && now - run.LastNear >= DespawnAfterMs && run.Slots.Any(s => s.HasCreature))
            {
                // nobody near for 2 minutes: the creatures go; the dead keep their timers
                foreach (var s in run.Slots)
                    if (s.HasCreature)
                    {
                        Kill(s);
                        s.RespawnAt = 0;
                    }
            }
        }
    }

    private bool IsAlive(Slot s)
    {
        try
        {
            return host.Alive(s.Entity);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void SpawnInto(Run run, Slot s, WorldPosition at, long now)
    {
        var spec = run.Spec;
        var order = new CreatureOrder(spec.What, CreatureOrders.Around(at, spec.Spread, _rng), spec.Level, spec.Health, spec.Damage, "game",
            TagPrefix + spec.Id, Transient: true, DespawnOnUnload: true);
        budget.SpawnedThisPass++;
        budget.Alive++;
        try
        {
            s.Pending = host.SpawnCreature(order);
        }
        catch (Exception e)
        {
            s.Pending = Task.FromException<EntityRef>(e);
        }
        Harvest(run, now);
    }

    /// <summary>Spawns that finished: their creature goes into its slot, or (refused) the slot waits and the spawner
    /// shows the reason.</summary>
    private void Harvest(Run run, long now)
    {
        foreach (var s in run.Slots)
        {
            if (s.Pending is not { IsCompleted: true } t) continue;
            s.Pending = null;
            if (t.IsCompletedSuccessfully && !t.Result.IsNone)
            {
                s.Entity = t.Result;
                s.RespawnAt = 0;
                if (run.Error?.StartsWith("place ", StringComparison.Ordinal) != true) run.Error = null;
                continue;
            }
            budget.Alive = Math.Max(0, budget.Alive - 1);
            var why = t.Exception?.GetBaseException().Message ?? "the spawn gave no creature";
            run.Error = "spawn refused: " + why;
            s.RespawnAt = now + Math.Max(RetryMs, run.Spec.RespawnSeconds * 1000L);
        }
    }

    private void HarvestOrphans()
    {
        for (var i = _orphans.Count - 1; i >= 0; i--)
        {
            var t = _orphans[i];
            if (!t.IsCompleted) continue;
            _orphans.RemoveAt(i);
            budget.Alive = Math.Max(0, budget.Alive - 1);
            if (!t.IsCompletedSuccessfully || t.Result.IsNone) continue;
            try
            {
                host.Destroy(t.Result);
            }
            catch (Exception)
            {
            }
        }
    }

    public SpawnerStatus Status(string id)
    {
        var run = _runs[id];
        var now = host.NowMs;
        long? next = null;
        foreach (var s in run.Slots)
            if (!s.HasCreature && s.Pending is null && s.RespawnAt > now) next = next is null ? s.RespawnAt : Math.Min(next.Value, s.RespawnAt);
        return new SpawnerStatus(id, run.Slots.Count(s => s.HasCreature), run.Active,
            next is { } n ? host.UnixMs + (n - now) : null, run.Error);
    }

    /// <summary>The live creatures of a spawner (lab and tests).</summary>
    public IReadOnlyList<EntityRef> Creatures(string id) =>
        _runs.TryGetValue(id, out var r) ? [.. r.Slots.Where(s => s.HasCreature).Select(s => s.Entity)] : [];

    public string? UsingPlace(string place) =>
        Specs.FirstOrDefault(s => string.Equals(s.Place, place, StringComparison.OrdinalIgnoreCase)) is { } s ? $"spawner '{s.Name}'" : null;
}

/// <summary>The spawners kept in <c>kiln/data/kiln-admin/spawners.json</c>, over the engine.</summary>
internal sealed class SpawnerStore(string file, SpawnerEngine engine)
{
    public SpawnerEngine Engine => engine;

    public void Load(Logger log)
    {
        foreach (var o in CreatureDataFile.Read(file, "spawners", log))
        {
            try
            {
                engine.Put(SpawnerSpec.Parse(o));
            }
            catch (AdminError e)
            {
                log.Warn($"{file}: a spawner skipped ({e.Message})");
            }
        }
    }

    public SpawnerSpec Set(JsonObject req, Func<string, bool> placeExists)
    {
        var id = CreatureDataFile.OptString(req, "id");
        var spec = SpawnerSpec.Parse(req, id);
        if (spec.Place is { } p && !placeExists(p)) throw new AdminError($"no place named '{p}'");
        // saved first: a spawner that can't be kept never runs (Put can despawn the old one's creatures)
        Write(CreatureDataFile.With(engine.Specs, spec, null, s => s.Id));
        engine.Put(spec);
        return spec;
    }

    public SpawnerSpec Remove(string? id)
    {
        var spec = (id is null ? null : engine.Get(id)) ?? throw new AdminError($"no spawner '{id}'");
        Write(CreatureDataFile.With(engine.Specs, null, spec.Id, s => s.Id));
        engine.Remove(spec.Id);
        return spec;
    }

    public void Save() => Write(engine.Specs);

    private void Write(IEnumerable<SpawnerSpec> specs) => CreatureDataFile.Write(file, "spawners", [.. specs.Select(s => (JsonNode)s.ToJson())]);

    public JsonArray ToJson() => [.. engine.Specs.Select(s =>
    {
        var o = s.ToJson();
        o["pos"] = engine.Where(s) is { } at ? Ops.Pos(at) : null;
        o["status"] = engine.Status(s.Id).ToJson();
        return (JsonNode)o;
    })];

    /// <summary>The <c>spawners</c> topic's data: every spawner's status and the alive count of them all.</summary>
    public JsonObject StatusJson(long unixMs) => new()
    {
        ["at"] = unixMs,
        ["alive"] = engine.Alive,
        ["spawners"] = new JsonArray([.. engine.Specs.Select(s => (JsonNode)engine.Status(s.Id).ToJson())]),
    };
}

internal static partial class Ops
{
    internal static SpawnerStore? Spawners { get; private set; }

    private static void RegisterSpawners(Bridge bridge, Logger log, ICreatureHost host, CreatureBudget budget)
    {
        var engine = new SpawnerEngine(host, budget, name => Places?.Get(name)?.Position);
        var store = new SpawnerStore(Path.Combine(DataDirectory, "spawners.json"), engine);
        store.Load(log);
        Spawners = store;
        _spawnerUsingPlace = engine.UsingPlace;
        bridge.Register("spawners_list", _ => store.ToJson());
        // {id?, name, what, place? | x,y,z, count, level?, health?, damage?, respawnSeconds, radius, spread?, enabled}
        bridge.Register("spawners_set", req =>
        {
            var s = store.Set(req, p => Places?.Get(p) is not null);
            log.Info($"kiln-admin: spawner {s.Id} '{s.Name}' set: {s.Count} x {s.What} at {(s.Place is { } p ? "place '" + p + "'" : s.Position.ToString())}, " +
                $"respawn {s.RespawnSeconds} s, radius {s.Radius:0} m, {(s.Enabled ? "on" : "off")}");
            return store.ToJson();
        });
        bridge.Register("spawners_remove", req =>
        {
            var s = store.Remove(Str(req, "id"));
            log.Info($"kiln-admin: spawner {s.Id} '{s.Name}' removed");
            return store.ToJson();
        });
        // {id}: one spawner starts over; {} every spawner
        bridge.Register("spawners_reset", req =>
        {
            if (Str(req, "id") is { } id)
            {
                if (!engine.Reset(id)) throw new AdminError($"no spawner '{id}'");
                log.Info($"kiln-admin: spawner {id} reset");
            }
            else
            {
                foreach (var s in engine.Specs.ToList()) engine.Reset(s.Id);
                log.Info("kiln-admin: every spawner reset");
            }
            return store.ToJson();
        });
    }
}
