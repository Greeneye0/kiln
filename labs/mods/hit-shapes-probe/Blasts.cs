// SPDX-License-Identifier: MIT
// "hs blasts": a blast reaches several parts at once, so it shows which of them counts, and what a factor of 0, a switch, another size, another side and
// another place do. Each blast is a real one of the game, owned by the bot. One line BLASTS: label -> what Kiln told of it.
using System.Text.Json.Nodes;
using Kiln;

namespace HitShapesProbe;

public sealed partial class HitShapesProbeMod
{
    private int? _forced;  // what the listener makes of the damage

    private async Task Blasts(EntityId bot)
    {
        await Away();
        var body = await Make("many", Beside(Where(bot), 0, 13));
        var plain = await Make("plain", Beside(Where(bot), 0, -13));
        foreach (var e in new[] { body, plain }) Creatures.Of(e).AiEnabled = false;
        var parts = await Parts(body, Many);
        await Still(body);
        await Still(plain);
        var said = new JsonObject
        {
            // the parts are no things of their own for a mod that looks around
            ["tracked"] = Spawn.Tracked.Count(t => parts.Any(p => p.PartEntity == t.Entity)), ["near"] = Creatures.Near(Where(body), 20).Count(e => parts.Any(p => p.PartEntity == e)),
            ["off_at_first"] = new JsonArray([.. parts.Where(p => !p.Enabled || !p.Active).Select(p => (JsonNode)(p.Name ?? ""))]), ["parts_of_plain"] = CreatureHitShapes.Get(plain).Count,
        };
        async Task Blast(string label, EntityId target, WorldPosition at, float radius, bool hears = true)
        {
            Hear(target, hears);
            await Steps(4);
            if (Combat.GetHealth(target) is { } h) Combat.SetHealth(target, h.Max);
            var before = Combat.GetHealth(target)?.Current ?? 0;
            var done = await Explosions.Explode(at, new ExplosionSpec
            {
                Owner = bot, Radius = radius, ExactRadius = false, Damage = new DamageSetup { Blunt = 100 },
                Look = radius > 2 ? ExplosionLook.Fireball : ExplosionLook.IceBolt, Reaction = HitReaction.Medium, PushBack = PushBack.Small,
            });
            await Steps(15);
            said[label] = new JsonObject
            {
                ["exploded"] = done.Exploded, ["hurt"] = _hurt.DeepClone(), ["damaged"] = _damaged.DeepClone(), ["pushed"] = _pushed.DeepClone(),
                ["lost"] = before - (Combat.GetHealth(target)?.Current ?? 0),
            };
            Hear(target, false);
        }
        WorldPosition Middle(EntityId e, float up) => Along(Where(e), new(0, up, 0));
        void Only(params string[] on)
        {
            foreach (var name in parts.Select(p => p.Name!).Distinct()) CreatureHitShapes.SetEnabled(body, name, on.Contains(name));
        }

        await Blast("plain", plain, Middle(plain, 1.2f), 2.6f);
        await Blast("all", body, Middle(body, 1.5f), 5);
        _forced = 123;
        await Blast("all_forced", body, Middle(body, 1.5f), 5);
        _forced = null;
        Only("shell");
        await Steps(6);
        await Blast("shell", body, Where(PartOf(body, "shell")), 1);
        Only("guard");  // factor 0
        await Steps(6);
        await Blast("guard_unheard", body, Where(PartOf(body, "guard")), 1, hears: false);
        _forced = 17;
        await Blast("guard_forced", body, Where(PartOf(body, "guard")), 1);
        _forced = null;
        Only();
        await Steps(6);
        await Blast("none_on", body, Middle(body, 1.5f), 5);
        Only("claw_r");  // the one that begins switched off
        await Steps(6);
        await Blast("claw_r", body, Where(PartOf(body, "claw_r")), 1);

        Only("claw_r", "head");
        await Steps(6);
        var (feet, high) = (Where(body), Where(PartOf(body, "head")));
        Creatures.Of(body).Scale = 2.5f;
        CreatureHitShapes.SetEnabled(body, "claw_r", false);  // in the step in which all parts are made anew
        await Steps(20);
        said["higher"] = R((Where(PartOf(body, "head")).Y - Where(body).Y) / (high.Y - feet.Y));
        said["part_scale"] = R(World.Transform(PartOf(body, "head"))?.Scale.X ?? 0);
        said["claw_r_on"] = CreatureHitShapes.IsEnabled(body, "claw_r");
        await Blast("bigger", body, Where(PartOf(body, "head")), 1);

        Creatures.Of(body).Faction = Faction.PlayerAlly;
        await Steps(10);
        await Blast("tamed", body, Where(PartOf(body, "head")), 1);
        Creatures.Of(body).Faction = Faction.Vukah;

        var (from, way) = (Where(body), Way(Where(body), Where(PartOf(body, "head"))));
        await Teleport.To(body, Beside(Where(body), 15, 0), new TeleportOptions { FindGround = true });
        await Steps(20);
        said["went"] = R(Way(from, Where(body)).Length());
        said["head_off_after_the_way"] = R((Way(Where(body), Where(PartOf(body, "head"))) - way).Length());
        await Blast("elsewhere", body, Where(PartOf(body, "head")), 1);
        await Away();
        Say("BLASTS", said);
    }
}
