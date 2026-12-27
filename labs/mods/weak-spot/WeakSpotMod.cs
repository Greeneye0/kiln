// SPDX-License-Identifier: MIT
// Lab probe. A creature of the game with a weak spot of the game's own, as it is, stands still before a bot. It uses nothing that the last release
// lacks, so both Kilns can be asked the same. One line "weak-spot: KIND {json}", then "DONE", or "FAILED" when a case could not be set up.
//   level N                the weapon in the bot's hand gets this level
//   aim spot|body METRES UP the creature is put so far in front of the bot, facing it: where to strike, so far above the weak spot's own place
//   hits                   what Kiln told of the hits on it since then
//   away                   it is taken away
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace WeakSpot;

public sealed class WeakSpotMod : Mod
{
    private const string Creature = "Enemy_Vukah_Melee", Of = "Weakspot";  // its helmet, a thing of its own on its head

    private readonly List<IDisposable> _hears = [];
    private JsonArray _hurt = [], _damaged = [];
    private EntityId _body, _spot;

    private void Say(string kind, JsonObject? data = null) => Log.Info($"weak-spot: {kind} {data?.ToJsonString()}".TrimEnd());

    public override void OnLoad()
    {
        _hears.Add(Events.On<EntityHurtEvent>(e =>
        {
            if (e.Target != _body || _body.IsNone) return;
            _hurt.Add(new JsonObject
            {
                ["part"] = Name(e.Part), ["is_spot"] = e.Part == _spot, ["flag"] = (e.Flags & HitFlags.Weakspot) != 0, ["crit"] = (e.Flags & HitFlags.Crit) != 0,
                ["amount"] = e.OriginalAmount, ["shape"] = Shape(e), ["blow"] = e.ImpactId,
            });
        }));
        _hears.Add(Events.On<EntityDamagedEvent>(e =>
        {
            if (e.RootTarget == _body && !_body.IsNone) _damaged.Add(new JsonObject { ["of"] = Name(e.Target), ["is_spot"] = e.IsWeakSpot, ["amount"] = e.Amount });
        }));
        Commands.Register("ws", ctx =>
        {
            if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
            _ = Do(ctx.Source.Player, ctx.Args.ToArray());
            ctx.Reply("started");
        }, CommandPermission.Everyone, "level N | aim spot|body METRES UP | hits | away", "lab: a creature of the game with a weak spot");
    }

    public override void OnUnload()
    {
        foreach (var h in _hears) h.Dispose();
    }

    private async Task Do(EntityId bot, string[] a)
    {
        try
        {
            switch (a[0])
            {
                case "level": await Level(bot, int.Parse(a[1], CultureInfo.InvariantCulture)); break;
                case "aim": await Aim(bot, a[1] == "spot", double.Parse(a[2], CultureInfo.InvariantCulture), double.Parse(a[3], CultureInfo.InvariantCulture)); break;
                case "hits": Say("HITS", new() { ["hurt"] = _hurt.DeepClone(), ["damaged"] = _damaged.DeepClone() }); break;
                case "away": Away(); break;
                default: throw new ArgumentException($"what is '{a[0]}'?");
            }
            Say("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new() { ["asked"] = string.Join(' ', a), ["why"] = $"{e.GetType().Name}: {e.Message}" });
        }
    }

    private async Task Level(EntityId bot, int level)
    {
        var held = Items.Held(bot);
        var before = Items.GearOf(held)?.Level;
        var did = await Items.SetLevel(held, level);
        await Steps(10);
        held = Items.Held(bot);
        Say("LEVEL", new() { ["item"] = held.Item.Value, ["before"] = before, ["after"] = Items.GearOf(held)?.Level, ["why"] = did.Reason });
    }

    private async Task Aim(EntityId bot, bool spot, double metres, double up)
    {
        var feet = Where(bot);
        var there = feet with { Z = feet.Z + metres };
        // a helmet that was struck off is gone for good: then another creature comes
        if (_body.IsNone || !World.Exists(_body) || !World.Exists(_spot) || Combat.GetHealth(_body) is not { Current: > 0 })
        {
            Away();
            await Steps(30);
            _body = await Spawn.Entity(Creature, Ground(there), 180, new SpawnOptions { Tag = "weak-spot", Flags = SpawnFlags.Transient });
            Creatures.Of(_body).AiEnabled = false;
            if (!await Until(() => !(_spot = SpotOf(_body)).IsNone, 10)) throw new InvalidOperationException($"{Creature} has no weak spot: {string.Join(", ", ChildrenOf(_body).Select(Name))}");
        }
        foreach (var e in new[] { _body, _spot })
            if (Combat.GetHealth(e) is { Max: > 0 } h) Combat.SetHealth(e, h.Max);
        await Teleport.To(_body, there with { Y = feet.Y + 0.5 }, new TeleportOptions { FindGround = true, YawDegrees = 180 });
        await Steps(10);
        var (last, still) = (Where(_body), 0);
        await Until(() =>
        {
            var now = Where(_body);
            still = now.DistanceTo(last) < 0.01 ? still + 1 : 0;
            last = now;
            return still >= 10;
        }, 5);
        (_hurt, _damaged) = ([], []);
        var at = spot ? Where(_spot) with { Y = Where(_spot).Y + up } : last with { Y = last.Y + 0.9 };
        Say("AIM", new()
        {
            ["what"] = spot ? "spot" : "body", ["up"] = up, ["at"] = At(at), ["body"] = At(last), ["spot"] = At(Where(_spot)), ["feet"] = At(Where(bot)), ["name"] = Name(_spot),
            ["health"] = Combat.GetHealth(_body)?.Max, ["spot_health"] = Combat.GetHealth(_spot)?.Max,
        });
    }

    private void Away()
    {
        if (!_body.IsNone && World.Exists(_body)) Spawn.Destroy(_body);
        _body = _spot = EntityId.None;
    }

    // A part of a creature names it in its ImpactHierarchy, so that a hit on the part goes on to the creature.
    private static IEnumerable<EntityId> ChildrenOf(EntityId body) => World.Find("ImpactHierarchy").Where(e => e != body && World.ReadBytes(e, "ImpactHierarchy") is { } b &&
        Enumerable.Range(0, b.Length / 4).Any(i => BitConverter.ToUInt32(b, 4 * i) == body.Value));

    private static EntityId SpotOf(EntityId body) => ChildrenOf(body).FirstOrDefault(e => Name(e).Contains(Of, StringComparison.Ordinal));

    private static string Name(EntityId e) => Spawn.Inspect(e)?.TemplateName ?? "";

    // new after 33.36, which has no such property
    private static string? Shape(EntityHurtEvent e) => typeof(EntityHurtEvent).GetProperty("HitShapeName")?.GetValue(e) as string;

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task<bool> Until(Func<bool> met, double seconds)
    {
        var end = Environment.TickCount64 + (long)(seconds * 1000);
        while (!met())
        {
            if (Environment.TickCount64 > end) return met();
            await Context.Scheduler.NextTick();
        }
        return true;
    }

    private static WorldPosition Ground(WorldPosition at) => Queries.GroundBelow(at with { Y = at.Y + 6 }, 20) is { Ok: true, Hit: { } hit } ? at with { Y = hit.Position.Y + 0.1 } : at with { Y = at.Y + 0.5 };
    private static WorldPosition Where(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"{e} has no place");
    private static JsonArray At(WorldPosition p) => new(Math.Round(p.X, 3), Math.Round(p.Y, 3), Math.Round(p.Z, 3));
}
