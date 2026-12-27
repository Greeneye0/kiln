// SPDX-License-Identifier: MIT
// Lab probe. "rt creative on|off" gives the player who types it Creative's rules. "rt pit MATERIAL FOG" puts a pit of that ground (16 the
// red deadly ground, 51 tar) under them and, with FOG 3, lets the game's Shroud program see deadly Shroud there. "rt watch SECONDS" follows
// every player and writes END with the least each one had. "rt deaths SECONDS" writes DEATHS with what each player's game did after their
// death: the actions one after the other and the states held at the end. It judges nothing. Lines: "CREATIVE|PIT|END|DEATHS|FAILED {json}".
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Kiln;

namespace RedTarLab;

public sealed class RedTarLabMod : Mod
{
    private readonly ConcurrentDictionary<uint, byte> _fog = new();
    private readonly ConcurrentDictionary<uint, byte> _ground = new();
    private readonly Dictionary<EntityId, RuleSet> _rules = [];
    private readonly Dictionary<EntityId, List<string>> _acts = [];
    private readonly HashSet<EntityId> _hadCreative = [];
    private bool _wrapped;

    private void Say(string kind, JsonObject data) => Log.Info($"{kind} {data.ToJsonString()}");

    public override void OnLoad() => Commands.Register("rt", ctx =>
    {
        if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
        _ = Do(ctx.Source.Player, ctx.Args.ToArray());
        ctx.Reply("started");
    }, CommandPermission.Everyone, "creative on|off|pit MATERIAL FOG|watch SECONDS|deaths SECONDS", "lab: a player in the deadly ground");

    private async Task Do(EntityId bot, string[] a)
    {
        try
        {
            if (a[0] == "pit") await Pit(bot, byte.Parse(a[1]), byte.Parse(a[2]));
            else if (a[0] == "creative") Creative(bot, a[1] == "on");
            else if (a[0] == "deaths") await Deaths(int.Parse(a[1]));
            else await Watch(int.Parse(a[1]));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new JsonObject { ["asked"] = string.Join(' ', a), ["why"] = $"{e.GetType().Name}: {e.Message}" });
        }
    }

    // /creative refuses a player whose own game has no kiln:rules channel, as a bot's; the rules on the server are the same
    private void Creative(EntityId bot, bool on)
    {
        if (_rules.Remove(bot, out var old)) old.Dispose();
        if (on) { _rules[bot] = Rules.Apply(bot, PlayerRules.Creative); _hadCreative.Add(bot); }
        Say("CREATIVE", new JsonObject { ["player"] = bot.Value, ["on"] = on });
    }

    private async Task Pit(EntityId bot, byte material, byte fog)
    {
        _ground[bot.Value] = material;
        if (fog != 0) { WrapFog(); _fog[bot.Value] = fog; }
        var p = World.Position(bot) ?? throw new InvalidOperationException("the player has no position");
        var c = Build.CellOf(p);
        var box = new CellBox(c.X - 4, c.Y - 24, c.Z - 4, 9, 24, 9);
        var cells = new Voxel[box.Count];
        Array.Fill(cells, Voxel.Of(material));
        var r = await Build.WriteAsync(box, cells);
        var read = await Build.ReadAsync(box);
        Say("PIT", new JsonObject
        {
            ["player"] = bot.Value, ["material"] = material, ["fog"] = fog, ["at"] = new JsonArray(p.X, p.Y, p.Z), ["changed"] = r.ToString(),
            ["there"] = read.Count(v => (v.Raw & 0xff) == material),
        });
    }

    private void WrapFog()
    {
        if (_wrapped) return;
        _wrapped = true;
        var made = Systems.Wrap<Ecs.Programs.FogResistanceUpdate>();
        if (!made.Ok) throw new InvalidOperationException(made.Reason);
        made.Wrap!.BeforeEach((ref Ecs.Programs.FogResistanceUpdate v) =>
        {
            if (!_fog.TryGetValue(v.Entity.Value, out var fog)) return;
            ref var sensor = ref Unsafe.AsRef(in v.EnvironmentSensor);
            Unsafe.As<Ecs.EnvironmentSensor, byte>(ref sensor) = fog;
        });
    }

    private static int[]? Values(EntityId e, string component)
    {
        if (World.ReadBytes(e, component) is not { Length: >= 8 } b || (b[6] & 1) == 0) return null;
        int at = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4)), n = b[7];
        if (at + n * 4 > b.Length) return null;
        return [.. Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at + i * 4)))];
    }

    // for that long: the least health and the least Shroud timer of each player, how deep they sank, and whether they died
    private async Task Watch(int seconds)
    {
        var players = Players.All.Select(p => p.Entity).ToArray();
        var least = players.ToDictionary(e => e, _ => (Health: int.MaxValue, Timer: int.MaxValue, Sunk: 0f, DiedAt: -1));
        var until = Environment.TickCount64 + seconds * 1000L;
        var step = 0;
        for (; Environment.TickCount64 < until; step++)
        {
            foreach (var e in players)
            {
                var l = least[e];
                if (Combat.GetHealth(e) is { } h)
                {
                    l.Health = Math.Min(l.Health, (int)h.Current);
                    if (h.Dead && l.DiedAt < 0) l.DiedAt = step;
                    if (h.Dead) Act(e);
                }
                if (Values(e, "FogResistance") is { Length: > 0 } timer) l.Timer = Math.Min(l.Timer, timer[0]);
                if (World.ReadBytes(e, "ServerSubmerge") is { Length: >= 4 } sink) l.Sunk = Math.Max(l.Sunk, BinaryPrimitives.ReadSingleLittleEndian(sink));
                least[e] = l;
            }
            await Context.Scheduler.NextTick();
        }
        var end = new JsonObject { ["steps"] = step };
        foreach (var (e, l) in least)
        {
            var name = (_rules.ContainsKey(e) ? "creative_" : "plain_") + (_ground.GetValueOrDefault(e.Value) == 16 ? "red" : "tar");
            end[name] = new JsonObject { ["health"] = l.Health, ["timer"] = l.Timer, ["sunk"] = Math.Round(l.Sunk, 1), ["died_at"] = l.DiedAt };
        }
        Say("END", end);
    }

    // the action a dead player plays, when it is another one than before; in the step of the death itself none has started yet
    private void Act(EntityId e)
    {
        if (!_acts.TryGetValue(e, out var acts)) _acts[e] = acts = [];
        var name = PlayerStates.Read(e)?.Action?.SequenceName ?? "none";
        if (acts.Count == 0 ? name != "none" : acts[^1] != name) acts.Add(name);
    }

    // Actor: sendDeathEvent +0xEAA, allowDeathSequence +0xEAB
    private async Task Deaths(int seconds)
    {
        var players = Players.All.Select(p => p.Entity).ToArray();
        for (var until = Environment.TickCount64 + seconds * 1000L; Environment.TickCount64 < until; await Context.Scheduler.NextTick())
            foreach (var e in players)
                if (Combat.GetHealth(e) is { Dead: true }) Act(e);
        var all = new JsonObject();
        foreach (var e in players)
        {
            var actor = World.ReadBytes(e, "Actor");
            var snap = PlayerStates.Read(e);
            var name = (_hadCreative.Contains(e) ? "creative_" : "plain_") + (_ground.GetValueOrDefault(e.Value) == 16 ? "red" : "tar");
            all[name] = new JsonObject
            {
                ["health"] = (int)(Combat.GetHealth(e)?.Current ?? -1), ["dead"] = Combat.GetHealth(e)?.Dead ?? false,
                ["acts"] = new JsonArray([.. _acts.GetValueOrDefault(e, []).Select(a => (JsonNode)a)]),
                ["states"] = new JsonArray([.. (snap?.Active ?? []).Select(a => (JsonNode)a.ToString())]),
                ["send"] = actor is { Length: > 0xEB0 } ? actor[0xEAA] : -1, ["allow"] = actor is { Length: > 0xEB0 } ? actor[0xEAB] : -1,
            };
        }
        Say("DEATHS", all);
    }
}
