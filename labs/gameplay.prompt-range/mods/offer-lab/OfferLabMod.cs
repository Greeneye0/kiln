// Lab probe: a bot stands still and types "ol go". The mod stands two things beside it, level with it and on whole metres: "near"
// 3 m away with a prompt of 4 m, "far" 5 m away on the other side with a prompt of 2 m (the control: it must stay dark). Then
// "ol watch LABEL N" writes, for N steps, what the game has on both. It judges nothing.
// Lines: "offers: PLACED|WATCHED|FAILED {json}".
using System.Text.Json.Nodes;
using Kiln;

namespace OfferLab;

public sealed class OfferLabMod : Mod
{
    private readonly Dictionary<string, EntityId> _things = [];

    private void Say(string kind, JsonObject data) => Log.Info($"offers: {kind} {data.ToJsonString()}");

    public override void OnLoad() => Commands.Register("ol", ctx =>
    {
        if (!ctx.Source.IsPlayer || ctx.Count == 0) { ctx.Reply("for a player"); return; }
        _ = Do(ctx.Source.Player, ctx.Args.ToArray());
        ctx.Reply("started");
    }, CommandPermission.Everyone, "go|watch LABEL N", "lab: prompts near a standing player");

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Do(EntityId bot, string[] a)
    {
        try
        {
            if (a[0] == "go") await Go(bot);
            else await Watch(bot, a[1], int.Parse(a[2]));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new JsonObject { ["asked"] = string.Join(' ', a), ["why"] = $"{e.GetType().Name}: {e.Message}" });
        }
    }

    // a prop the game itself gives neither a prompt nor a range: a range of its own stays as it is
    private static string Plain()
    {
        static bool Has(GameDataEntry t, string c)
        {
            try { return t.GetJson(c) != null; }
            catch (KeyNotFoundException) { return false; }
        }
        return Content.Templates.Where(t => t.Name.StartsWith("Prop_Deco", StringComparison.Ordinal))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .First(t => !Has(t, "CheckPlayerInRange") && !Has(t, "InteractionOfferRuntime") && !Has(t, "ClientInteractionOffer")).Name;
    }

    private async Task Go(EntityId bot)
    {
        var p = World.Position(bot) ?? throw new InvalidOperationException("the bot has no position");
        double x = Math.Floor(p.X), z = Math.Floor(p.Z);
        var template = Plain();
        var options = new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "offer-lab" };
        _things["near"] = await Spawn.Entity(template, new WorldPosition(x + 3.5, p.Y, z + 0.5), 0, options);
        _things["far"] = await Spawn.Entity(template, new WorldPosition(x - 4.5, p.Y, z + 0.5), 0, options);
        await Steps(60);
        var before = new JsonObject { ["near"] = Now(_things["near"]), ["far"] = Now(_things["far"]) };
        Offers.Add(_things["near"], "Ring the bell", 0, _ => { }, new OfferOptions { RangeMeters = 4 });
        Offers.Add(_things["far"], "Ring the bell", 0, _ => { }, new OfferOptions { RangeMeters = 2 });
        Say("PLACED", new JsonObject { ["template"] = template, ["bot"] = At(bot), ["before"] = before });
        await Watch(bot, "standing", 90);
    }

    private static JsonArray? At(EntityId e) => World.Position(e) is { } p ? new JsonArray(Math.Round(p.X, 3), Math.Round(p.Y, 3), Math.Round(p.Z, 3)) : null;

    private static JsonObject Now(EntityId e)
    {
        var range = World.ReadBytes(e, "CheckPlayerInRange");
        var offer = World.ReadBytes(e, "InteractionOfferRuntime");
        return new JsonObject
        {
            ["exists"] = World.Exists(e), ["range"] = range is { Length: > 0 } ? range[0] : null, ["inRange"] = World.Has(e, "PlayerInRange"),
            ["isOffered"] = offer is null ? null : Reflected.Component(e, "InteractionOfferRuntime") is { } o ? o.Get<bool>("isOffered") : null, ["status"] = Offers.Status(e).ToString(), ["at"] = At(e),
        };
    }

    // every step for `steps` steps; only the changes are written, with the step they came in
    private async Task Watch(EntityId bot, string label, int steps)
    {
        var r = new JsonObject { ["label"] = label, ["steps"] = steps };
        var places = new JsonArray();
        var last = new Dictionary<string, string>();
        foreach (var name in _things.Keys) r[name] = new JsonArray();
        var lastBot = "";
        for (var i = 0; i <= steps; i++)
        {
            var at = At(bot);
            if (at?.ToJsonString() is { } now && now != lastBot) { places.Add(new JsonObject { ["step"] = i, ["at"] = at }); lastBot = now; }
            foreach (var (name, e) in _things)
            {
                var s = Now(e);
                var text = s.ToJsonString();
                if (last.GetValueOrDefault(name) == text) continue;
                last[name] = text;
                s["step"] = i;
                ((JsonArray)r[name]!).Add(s);
            }
            await Steps(1);
        }
        r["bot"] = places;
        Say("WATCHED", r);
    }
}
