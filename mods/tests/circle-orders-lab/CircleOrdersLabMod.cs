// SPDX-License-Identifier: MIT
// Lab probe for creatures.circle-and-orders.
//   col place                    the caller is put on open ground
//   col dragon <air|ground>      a Young Dragon, 20 m from the caller and 25 m up; or one that the game's own event then set down
//   col circle <left|right> <s>  it circles the caller's place, 30 m wide, 25 m up, without attacks; every place it had goes into the answer
//   col around <player's name>   it circles that player; col follow <s> tells how close the centre keeps to them
//   col perch                    it flies to a place 6 m above the ground and stays
//   col stop <s>                 the order ends, and the dragon is watched for that long
//   col away                     takes everything away
//   col door                     a wolf and a door 6 m apart, 40 m from the caller
//   col watch <s> [me]           what the wolf does to the door, or to the caller, step by step, while another loader's order holds and after it
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace CircleOrdersLab;

public sealed class CircleOrdersLabMod : Mod
{
    private const string Me = "circle-orders-lab", Dragon = "Enemy_Boss_Fog_Dragon", Wolf = "Enemy_Wildbeast_Wolf_earlygame", Door = "Prop_Door_Small_Wood_Crafted";
    private const float Radius = 30, Height = 25;
    private static readonly WorldPosition Plateau = new(3024.25, 903.0, 1548.25);
    private static readonly SpawnOptions Options = new() { Tag = Me, Flags = SpawnFlags.Transient | SpawnFlags.NoTrack };

    private EntityId _dragon, _wolf, _door, _around, _land;
    private CircleState? _own;  // the circle the dragon had when its first order came

    private readonly System.Collections.Concurrent.ConcurrentQueue<(long Time, uint Attacker, uint Target)> _attacks = new();

    public override void OnLoad()
    {
        // the game's own word for an attack that begins: 8 bytes of time, who, whom
        EcsPrograms.Bind("attacks", ctx =>
        {
            foreach (var e in ctx.ReadEvents("EnemyAttackStartedEvent"))
                _attacks.Enqueue((BitConverter.ToInt64(e), BitConverter.ToUInt32(e[8..]), BitConverter.ToUInt32(e[12..])));
        });
        EcsPrograms.Bind("land", ctx =>
        {
            if (_land.IsNone || GameTypes.Find("StopFlyingEvent") is not { } type || type.Field("targetId")?.Offset is not { } at) return;
            var data = new byte[type.Size];
            BitConverter.TryWriteBytes(data.AsSpan(at, 4), _land.Value);
            if (ctx.EmitEvent("StopFlyingEvent", data)) _land = default;
        });
        Context.Tick.Post += Heal;
        Commands.Register("col", OnCommand, usage: "<place|dragon|circle|around|follow|perch|stop|away|door|watch>", description: "Circle and orders lab");
    }

    public override void OnUnload() => Away();

    private void Tell(string kind, JsonObject what) => Log.Info($"{Me}: {kind} {what.ToJsonString()}");

    private void OnCommand(CommandContext ctx) => _ = Run([.. ctx.Args], ctx.Source.Player);

    private async Task Run(string[] args, EntityId player)
    {
        try
        {
            if (player.IsNone) throw new InvalidOperationException("no player asked");
            switch (args.FirstOrDefault())
            {
                case "place": await Place(player); break;
                case "dragon": await MakeDragon(player, args[1] == "air"); break;
                case "circle": await Circle(player, args[1] == "left" ? CircleDirection.Left : CircleDirection.Right, Num(args[2])); break;
                case "around":
                    _around = Players.All.FirstOrDefault(p => p.InGame && p.Name.EndsWith(args[1], StringComparison.Ordinal))?.Entity ?? throw new InvalidOperationException($"no player {args[1]}");
                    Order("AROUND", CircleOrder.Of(_around) with { Radius = Radius, Height = Height, HoldFire = true });
                    break;
                case "follow": await Follow(Num(args[1])); break;
                case "perch": await Perch(player); break;
                case "stop": await Stop(Num(args[1])); break;
                case "away": Away(); break;
                case "door": await MakeDoor(player); break;
                case "watch": await Watch(Num(args[1]), args.Length > 2 ? player : _door); break;
                default: throw new ArgumentException($"unknown: {string.Join(' ', args)}");
            }
            Log.Info($"{Me}: DONE");
        }
        catch (Exception e)
        {
            Log.Info($"{Me}: FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private static double Num(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private static double Round(double x) => Math.Round(x, 2);

    private static double Flat(WorldPosition a, WorldPosition b) => double.Hypot(a.X - b.X, a.Z - b.Z);

    private static WorldPosition Here(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"{e} is not in the world");

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    /// <summary>A dragon's fire and a wolf's teeth hurt a bot: it has to last to the end.</summary>
    private void Heal(in TickInfo tick)
    {
        if (tick.Step % 300 != 0) return;
        foreach (var p in Players.All)
            if (p.InGame) Combat.Heal(p.Entity, 100000);
    }

    private void Away()
    {
        foreach (var e in new[] { _dragon, _wolf, _door })
            if (!e.IsNone && World.Exists(e)) Spawn.Destroy(e);
        _dragon = _wolf = _door = default;
        _own = null;
    }

    /// <summary>The ground there, looked for from 30 m above; null where nothing is loaded.</summary>
    private static double? Ground(double x, double y, double z) => Queries.GroundBelow(new WorldPosition(x, y + 30, z), 90) is { Ok: true, Hit: { } hit } ? hit.Position.Y : null;

    private async Task Place(EntityId player)
    {
        var start = Here(player);
        var altars = World.Find("PlayerSpawnPoint").Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == 1)
            .Select(World.Position).OfType<WorldPosition>().Where(p => Flat(p, start) > 400).OrderBy(p => Flat(p, start)).ToArray();
        var to = altars.Length == 0 ? Plateau : altars[0] with { X = altars[0].X + 12 };
        var went = await Teleport.To(player, to, new TeleportOptions { FindGround = true });
        double? ground = null;
        for (var i = 0; i < 600 && ground is null; i++)
        {
            await Context.Scheduler.NextTick();
            var at = Here(player);
            ground = Ground(at.X, at.Y, at.Z);
        }
        await Steps(120);
        var now = Here(player);
        Tell("PLACE", new() { ["moved"] = went.Moved, ["at"] = new JsonArray(Round(now.X), Round(now.Y), Round(now.Z)), ["ground"] = ground is { } g ? Round(g) : null });
    }

    private async Task MakeDragon(EntityId player, bool air)
    {
        Away();
        var at = Here(player);
        var place = new WorldPosition(at.X + 20, (Ground(at.X + 20, at.Y, at.Z) ?? at.Y) + (air ? Height : 0.5), at.Z);
        _dragon = await Spawn.Entity(Dragon, place, 0f, Options);
        for (var i = 0; i < 900 && Creatures.Of(_dragon).State.ToString() == "Spawning"; i++) await Context.Scheduler.NextTick();
        await Steps(10);
        for (var i = 0; !air && i < 20 && Creatures.Of(_dragon).Circling is { Flying: true }; i++)
        {
            _land = _dragon;
            await Steps(30);
        }
        Tell("DRAGON", new() { ["entity"] = _dragon.Value, ["now"] = Say(Creatures.Of(_dragon).Circling), ["above"] = Above() });
    }

    private static JsonObject? Say(CircleState? c) => c is null ? null : new()
    {
        ["phase"] = c.Phase.ToString(), ["now"] = c.CirclingNow, ["flying"] = c.Flying, ["mine"] = c.Mine, ["lost"] = c.TargetLost, ["held"] = c.HoldingFire,
        ["state"] = c.State.ToString(), ["detail"] = c.Detail, ["radius"] = Round(c.Radius), ["height"] = Round(c.Height), ["direction"] = c.Direction.ToString(),
        ["center"] = new JsonArray(Round(c.Center.X), Round(c.Center.Y), Round(c.Center.Z)),
    };

    private double? Above()
    {
        var p = Here(_dragon);
        // down from the dragon itself: from above it the ray would start over what it flies under
        return Queries.GroundBelow(new WorldPosition(p.X, p.Y + 1, p.Z), 150) is { Ok: true, Hit: { } hit } ? Round(p.Y - hit.Position.Y) : null;
    }

    private void Order(string kind, CircleOrder order)
    {
        var r = Creatures.Of(_dragon).Circle(order);
        Tell(kind, new() { ["ok"] = r.Ok, ["reason"] = r.Reason });
    }

    private async Task Circle(EntityId player, CircleDirection way, double seconds)
    {
        var center = Here(player);
        _own ??= Creatures.Of(_dragon).Circling;
        Order("ORDER", CircleOrder.Of(center) with { Radius = Radius, Height = Height, Direction = way, HoldFire = true });
        double turned = 0, far = 0;
        double? angle = null, taken = null;
        var began = DateTime.UtcNow;
        var phases = new Dictionary<string, int>();
        List<double> radii = [], heights = [];
        while ((DateTime.UtcNow - began).TotalSeconds < seconds)
        {
            await Steps(3);
            var c = Creatures.Of(_dragon).Circling;
            var name = c is null ? "gone" : $"{c.Phase}/{c.State}{(c.Flying ? "" : "/ground")}";
            phases[name] = phases.GetValueOrDefault(name) + 1;
            if (c is { CirclingNow: true, Flying: true }) taken ??= (DateTime.UtcNow - began).TotalSeconds;
            var p = Here(_dragon);
            far = Math.Max(far, Flat(p, center));
            if (taken is not { } since || (DateTime.UtcNow - began).TotalSeconds < since + 10) continue;  // on its way there
            var a = Math.Atan2(p.Z - center.Z, p.X - center.X);
            if (angle is { } was) turned += Math.IEEERemainder(a - was, 2 * Math.PI);
            angle = a;
            radii.Add(Flat(p, center));
            heights.Add(p.Y - center.Y);
        }
        radii.Sort();
        heights.Sort();
        Tell("CIRCLE", new()
        {
            ["way"] = way.ToString(), ["began_after_s"] = taken is { } t ? Round(t) : null, ["turned_degrees"] = Math.Round(turned * 180 / Math.PI), ["farthest"] = Round(far),
            ["radius"] = Middle(radii), ["height"] = Middle(heights), ["samples"] = radii.Count, ["phases"] = new JsonObject(phases.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)x.Value))),
            ["last"] = Say(Creatures.Of(_dragon).Circling), ["above"] = Above(),
        });
    }

    private static JsonArray? Middle(List<double> x) => x.Count == 0 ? null : new JsonArray(Round(x[x.Count / 10]), Round(x[x.Count / 2]), Round(x[x.Count * 9 / 10]));

    private async Task Follow(double seconds)
    {
        var began = DateTime.UtcNow;
        double gap = 0;
        WorldPosition? first = null;
        double way = 0;
        while ((DateTime.UtcNow - began).TotalSeconds < seconds)
        {
            await Context.Scheduler.NextTick();
            if (World.Position(_around) is not { } p || Creatures.Of(_dragon).Circling is not { } c) break;
            first ??= p;
            way = Math.Max(way, Flat(p, first.Value));
            gap = Math.Max(gap, Flat(p, c.Center));
        }
        Tell("FOLLOW", new() { ["gap"] = Round(gap), ["way"] = Round(way), ["there"] = World.Exists(_around), ["last"] = Say(Creatures.Of(_dragon).Circling) });
    }

    private async Task Perch(EntityId player)
    {
        var at = Here(player);
        var to = new WorldPosition(at.X + 15, (Ground(at.X + 15, at.Y, at.Z) ?? at.Y) + 6, at.Z);
        var r = Creatures.Of(_dragon).FlyTo(to);
        var least = double.MaxValue;
        double late = 0;
        for (var i = 0; i < 1500; i++)
        {
            await Context.Scheduler.NextTick();
            var p = Here(_dragon);
            var d = double.Hypot(Flat(p, to), p.Y - to.Y);
            least = Math.Min(least, d);
            if (i >= 1200) late = Math.Max(late, d);
        }
        Tell("PERCH", new() { ["ok"] = r.Ok, ["reason"] = r.Reason, ["nearest"] = Round(least), ["farthest_at_the_end"] = Round(late), ["last"] = Say(Creatures.Of(_dragon).Circling), ["above"] = Above() });
    }

    private async Task Stop(double seconds)
    {
        var was = Creatures.Of(_dragon).StopCircling();
        var atOnce = Creatures.Of(_dragon).Circling;  // before the game's own mind runs again
        await Steps(2);
        var after = Creatures.Of(_dragon).Circling;
        var began = DateTime.UtcNow;
        double? landed = null;
        while ((DateTime.UtcNow - began).TotalSeconds < seconds)
        {
            await Steps(5);
            if (landed is null && Creatures.Of(_dragon).Circling is { Flying: false }) landed = (DateTime.UtcNow - began).TotalSeconds;
        }
        Tell("STOP", new()
        {
            ["had_one"] = was, ["own"] = Say(_own), ["at_once"] = Say(atOnce), ["after"] = Say(after), ["landed_after_s"] = landed is { } t ? Round(t) : null, ["last"] = Say(Creatures.Of(_dragon).Circling), ["above"] = Above(),
        });
    }

    // ---- a wolf at a door ----

    /// <summary>Six even metres, as far from the player as there are: the door on the near end, the wolf on the far one.</summary>
    private static (WorldPosition Door, WorldPosition Wolf, float Yaw)? Flat6(WorldPosition at)
    {
        for (var far = 40; far >= 20; far -= 5)
            for (var yaw = 0; yaw < 360; yaw += 30)
            {
                var (x, z) = (Math.Sin(yaw * Math.PI / 180), Math.Cos(yaw * Math.PI / 180));
                var way = new List<WorldPosition>();
                for (var d = -1; d <= 7; d++)
                    if (Ground(at.X + x * (far + d), at.Y, at.Z + z * (far + d)) is { } g) way.Add(new(at.X + x * (far + d), g, at.Z + z * (far + d)));
                if (way.Count == 9 && way.Zip(way.Skip(1)).All(p => Math.Abs(p.First.Y - p.Second.Y) < 0.35)) return (way[1], way[7], yaw);
            }
        return null;
    }

    private async Task MakeDoor(EntityId player)
    {
        Away();
        var at = Here(player);
        (WorldPosition Door, WorldPosition Wolf, float Yaw)? flat = null;
        for (var i = 0; i < 600 && (flat = Flat6(at)) is null; i += 30) await Steps(30);  // the ground out there comes a little after the player
        var (door, wolf, yaw) = flat ?? throw new InvalidOperationException("no even ground for a door within 40 m");
        _door = await Spawn.Entity(Door, door, yaw, Options);
        for (var i = 0; i < 5; i++)  // it walks about until it has its order: one that went too near makes room for another
        {
            if (!_wolf.IsNone) Spawn.Destroy(_wolf);
            _wolf = await Spawn.Entity(Wolf, wolf with { Y = wolf.Y + 0.3 }, (yaw + 180) % 360, Options);
            await Steps(120);
            if (Flat(Here(_wolf), Here(_door)) is >= 5 and <= 8) break;
        }
        Tell("DOOR", new()
        {
            ["door"] = _door.Value, ["wolf"] = _wolf.Value, ["apart"] = Round(Flat(Here(_wolf), Here(_door))), ["state"] = Creatures.Of(_wolf).State.ToString(),
            ["closed"] = World.ReadBytes(_door, "ServerToggleState")?[0],
        });
    }

    private async Task Watch(double seconds, EntityId aim)
    {
        var began = DateTime.UtcNow;
        var wolf = Creatures.Of(_wolf);
        var changes = new JsonArray();
        var swings = new JsonArray();
        var metres = new JsonArray();
        string last = "";
        var actions = new JsonArray();
        (uint, long, int)? action = Abilities.SequenceOf(_wolf);
        _attacks.Clear();
        var second = -1;
        while (true)
        {
            var t = (DateTime.UtcNow - began).TotalSeconds;
            if (t >= seconds) break;
            await Context.Scheduler.NextTick();
            if (!wolf.Exists) { last = "gone"; break; }
            var state = wolf.State;
            var target = wolf.Target;
            var now = $"{state} {(target == aim ? "aim" : target.IsNone ? "nobody" : "other")}";
            if (now != last && changes.Count < 200) changes.Add(new JsonArray(Round(t), now));
            last = now;
            while (_attacks.TryDequeue(out var a))
                if (a.Attacker == _wolf.Value && swings.Count < 200) swings.Add(new JsonArray(Round(t), a.Target == aim.Value, a.Time));
            if (Abilities.SequenceOf(_wolf) is { } doing && doing != action)
            {
                if (doing.Sequence != 0 && actions.Count < 200) actions.Add(new JsonArray(Round(t), Content.Sequences.Get($"0x{doing.Sequence:x8}")?.Name ?? $"0x{doing.Sequence:x8}"));
                action = doing;
            }
            if ((int)t == second) continue;
            second = (int)t;
            metres.Add(Round(Flat(Here(_wolf), Here(aim))));
        }
        Tell("WATCH", new() { ["swings"] = swings, ["actions"] = actions, ["changes"] = changes, ["metres_each_second"] = metres, ["last"] = last });
    }
}
