// SPDX-License-Identifier: MIT
// Lab probe. "clock ready" takes the bot to open ground, beside the bots that are there already, and removes wild creatures around it.
// "clock LABEL SECONDS" measures the server's steps for so long: one line "step-clock: CLOCK {json}", then "DONE". Milliseconds.
//   step  from the mods' turn at the start of a step to their turn at its end: the game's whole step
//   lead  from the start of the step to the mods' turn, where Kiln's own services work. It has an unknown constant in it that is the same for
//         one start of the server, so only the difference between two lines of one start says something
//   whole from step to step, with what the server does between two steps: it sends to the players there, and sleeps when it has time left
//   programs  some programs that work on colliders: milliseconds for each step, added up over all threads they run on, then entities, then calls
//   sent  to Kiln's fake player each second: kB, updates of entities, and entities that were looked at and had not changed. null without one: the
//         game sends a bot nothing
using System.Diagnostics;
using System.Text.Json.Nodes;
using Kiln;

namespace StepClock;

public sealed class StepClockMod : Mod
{
    private static readonly WorldPosition Open = new(3845.25, 770, 1480.25);  // open ground of the game's world, which lies at 766 there and falls away by a quarter
    private const double Between = 10;  // metres from bot to bot

    private static readonly string[] Timed = ["kiln_hit_shapes", "collider", "move_colliders", "collider_system", "collider_grid_join", "collider_physics", "last_transform"];

    /// <summary>A clock around one of the game's programs.</summary>
    private sealed class Meter
    {
        [ThreadStatic] private static long _since;  // a thread runs one program at a time
        private long _ticks, _entities, _slices;
        public string? Off;

        public void Begin(ref Slice s) => _since = Stopwatch.GetTimestamp();
        public void End(ref Slice s)
        {
            Interlocked.Add(ref _ticks, Stopwatch.GetTimestamp() - _since);
            Interlocked.Add(ref _entities, s.Count);
            Interlocked.Increment(ref _slices);
        }
        public (double Ms, long Entities, long Slices) Take() =>
            (Interlocked.Exchange(ref _ticks, 0) * 1000.0 / Stopwatch.Frequency, Interlocked.Exchange(ref _entities, 0), Interlocked.Exchange(ref _slices, 0));
    }

    private readonly Dictionary<string, Meter> _meters = [];
    private readonly List<double> _steps = [], _leads = [];
    private readonly Dictionary<EntityId, WorldPosition> _homes = [];
    private double _began;  // when the step began, by the core's clock, from an unknown moment on
    private long _pre;
    private int _breaks;    // steps whose start the core did not count from the one before: after one, `lead` has another constant
    private bool _measures;

    private void Say(string kind, JsonObject? data = null) => Log.Info($"step-clock: {kind} {data?.ToJsonString()}".TrimEnd());

    public override void OnLoad()
    {
        Context.Tick.Pre += Pre;
        Context.Tick.Post += Post;
        foreach (var name in Timed)
        {
            var meter = _meters[name] = new();
            var made = Systems.Wrap(name, new WrapOptions { Priority = -1000 });  // the innermost: other stages are not counted
            if (made.Ok) made.Wrap!.Before(meter.Begin).After(meter.End);
            else meter.Off = made.Reason;
        }
        Sent();
        Commands.Register("clock", ctx =>
        {
            if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
            _ = Do(ctx.Source.Player, ctx.Args.ToArray());
            ctx.Reply("started");
        }, CommandPermission.Everyone, "ready | LABEL SECONDS", "lab: takes a bot to open ground, and measures the server's steps");
    }

    public override void OnUnload()
    {
        Context.Tick.Pre -= Pre;
        Context.Tick.Post -= Post;
    }

    private void Pre(in TickInfo tick)
    {
        _pre = Stopwatch.GetTimestamp();
        if (tick.WallDeltaMs <= 0) _breaks++;
        _began += tick.WallDeltaMs;
        if (_measures) _leads.Add(_pre * 1000.0 / Stopwatch.Frequency - _began);
    }

    private void Post(in TickInfo tick)
    {
        if (_measures && _leads.Count > _steps.Count) _steps.Add(Stopwatch.GetElapsedTime(_pre).TotalMilliseconds);
    }

    private async Task Do(EntityId player, string[] a)
    {
        try
        {
            if (a[0] == "ready") await Ready(player);
            else await Measure(a[0], double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture));
            Say("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new() { ["asked"] = string.Join(' ', a), ["why"] = $"{e.GetType().Name}: {e.Message}" });
        }
    }

    private async Task Measure(string label, double seconds)
    {
        if (_measures) throw new InvalidOperationException("it is measuring already");
        _steps.Clear();
        _leads.Clear();
        var sent = Sent();
        foreach (var m in _meters.Values) m.Take();
        var began = Stopwatch.GetTimestamp();
        _measures = true;
        while (Stopwatch.GetElapsedTime(began).TotalSeconds < seconds) await Context.Scheduler.NextTick();
        _measures = false;
        var took = Stopwatch.GetElapsedTime(began).TotalSeconds;
        var (bytes, updates, same) = Sent() is var now ? (now.Bytes - sent.Bytes, now.Updates - sent.Updates, now.Same - sent.Same) : default;
        var fake = Rows().Any();
        var programs = new JsonObject();
        foreach (var (name, m) in _meters)
        {
            var (ms, entities, slices) = m.Take();
            programs[name] = (m.Off ?? (slices == 0 ? "never ran" : null)) is { } off ? off
                : new JsonArray(Math.Round(ms / _steps.Count, 4), Math.Round((double)entities / _steps.Count, 1), Math.Round((double)slices / _steps.Count, 1));
        }
        var players = Players.All.Where(p => p.InGame).Select(p => World.Position(p.Entity)).OfType<WorldPosition>().ToList();
        Say("CLOCK", new()
        {
            ["label"] = label, ["steps"] = _steps.Count, ["rate"] = Math.Round(_steps.Count / took, 1), ["breaks"] = _breaks,
            ["step"] = At(_steps, 0.5), ["step_mean"] = Math.Round(_steps.Average(), 4), ["step_p95"] = At(_steps, 0.95), ["step_max"] = At(_steps, 1),
            ["lead"] = At(_leads, 0.5), ["lead_mean"] = Math.Round(_leads.Average(), 4), ["whole"] = Math.Round(took * 1000 / _steps.Count, 4), ["programs"] = programs,
            ["sent"] = fake ? new JsonArray(Math.Round(bytes / took / 1000, 2), Math.Round(updates / took, 1), Math.Round(same / took, 1)) : null,
            ["players"] = players.Count, ["apart"] = Math.Round(players.SelectMany(p => players.Select(p.DistanceTo)).DefaultIfEmpty(0).Max(), 1),
            ["entities"] = World.EntityCount,
        });
    }

    private static IEnumerable<ReplPeerStats> Rows() => Replication.Stats().Where(r => r.Fake && r.Channel == ReplChannel.Client);

    /// <summary>What the game sent the fake player since the counters began. The first call turns them on.</summary>
    private static (long Bytes, long Updates, long Same) Sent()
    {
        var rows = Rows().ToList();
        return (rows.Sum(r => r.Bytes), rows.Sum(r => r.Updates), rows.Sum(r => r.Unchanged));
    }

    private static double At(List<double> values, double part)
    {
        var sorted = values.Order().ToArray();
        return Math.Round(sorted[(int)((sorted.Length - 1) * part)], 4);
    }

    private async Task Ready(EntityId player)
    {
        if (!_homes.TryGetValue(player, out var at)) _homes[player] = at = Open with { X = Open.X + Between * _homes.Count };
        await Build.Load(Build.BoxAround(at, 20, 30, 20));
        await Teleport.To(player, at with { Y = await Floor(at) + 0.5 }, new TeleportOptions { FindGround = true });
        var (last, still, end) = (at, 0, Environment.TickCount64 + 20000);
        while (still < 20)
        {
            if (Environment.TickCount64 > end) throw new InvalidOperationException($"the bot does not come to rest: {last}");
            await Context.Scheduler.NextTick();
            var now = World.Position(player) ?? throw new InvalidOperationException("the bot has no place");
            still = now.DistanceTo(last) < 0.01 ? still + 1 : 0;
            last = now;
        }
        if (Math.Abs(last.X - at.X) > 3 || Math.Abs(last.Z - at.Z) > 3) throw new InvalidOperationException($"the bot stands at {last}, meant {at}");
        var wild = World.Find("Actor").Where(e => !Players.IsPlayer(e) && World.Position(e) is { } p && p.DistanceTo(last) < 80 &&
            Combat.TryGetHealth(e, out var h) && h.Current > 0).ToList();
        foreach (var e in wild) await Combat.Kill(e);
        Say("READY", new() { ["at"] = new JsonArray(Math.Round(last.X, 2), Math.Round(last.Y, 2), Math.Round(last.Z, 2)), ["wild"] = wild.Count });
    }

    private static async Task<double> Floor(WorldPosition near)
    {
        var box = Build.BoxAround(near, 0.1, 48, 0.1);
        if (!Build.TryRead(box, out var cells) || cells is not { Length: > 0 })
        {
            await Build.Load(box);
            if (!Build.TryRead(box, out cells) || cells is not { Length: > 0 }) throw new InvalidOperationException($"no terrain read at {near}");
        }
        var top = Array.FindLastIndex(cells, c => !c.IsAir);
        if (top < 0) throw new InvalidOperationException($"no ground within 48 m above and below {near}");
        var layer = top / (box.SizeX * box.SizeZ);
        if (layer >= box.SizeY - 2) throw new InvalidOperationException($"no open ground at {near}: rock 48 m up");
        return Build.CornerOf(new CellPos(box.X, box.Y + layer, box.Z)).Y + Build.Grid!.CellSize;
    }
}
