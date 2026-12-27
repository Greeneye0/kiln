// SPDX-License-Identifier: MIT
// Lab probe for gamedata.template_flags (farCulling mirroring into live TemplateInfo).
// Picks two normal-range vanilla creature templates (farCulling: false originally), sets farCulling: true on one,
// reads the server's per-peer relevance state map (kiln.repl.net peer_entities) for the calling bot at 60, 150, 195
// and 205 m, then resets farCulling and checks 60 and 150 m.
// Lines: "SETUP|PROBE|REVERT|DONE|FAILED ...". Judges nothing.
using System.Reflection;
using System.Text.Json.Nodes;
using Kiln;

namespace FarRangeLab;

public sealed class FarRangeLabMod : Mod
{
    private void Say(string kind, JsonObject data) => Log.Info($"{kind} {data.ToJsonString()}");

    public override void OnLoad() => Commands.Register("fr", ctx =>
    {
        if (!ctx.Source.IsPlayer) { ctx.Reply("for a player"); return; }
        _ = Run(ctx.Source.Player);
        ctx.Reply("started");
    }, CommandPermission.Everyone, "run", "lab: farCulling replication relevance range probe");

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static Func<uint, (uint Entity, uint CreateTick)[]?> BindPeerEntities()
    {
        var replAsm = typeof(Replication).Assembly;
        var hostType = replAsm.GetType("Kiln.SidecarServer+Host")
            ?? throw new InvalidOperationException("Kiln.SidecarServer+Host type not found in Kiln.Replication");
        var host = Activator.CreateInstance(hostType, nonPublic: true)
            ?? throw new InvalidOperationException("could not instantiate Kiln.SidecarServer+Host");
        var method = hostType.GetMethod("PeerEntities", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PeerEntities method not found on Kiln.SidecarServer+Host");
        return peer => ((uint Entity, uint CreateTick)[]?)method.Invoke(host, [peer]);
    }

    private static bool NormalCreature(GameDataEntry t)
    {
        try
        {
            return !t.Original("farCulling").Bool && !t.Get("farCulling").Bool && !t.Original("omitTransformReplication").Bool;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static (GameDataEntry Far, GameDataEntry Twin) PickTemplates()
    {
        string[] preferred = ["Enemy_Vukah_Melee", "Enemy_Vukah_Slinger", "Enemy_Vukah_Brawler", "Animal_Turtle"];
        var picked = new List<GameDataEntry>();
        foreach (var name in preferred)
        {
            if (Content.Templates.Get(name) is { } e && NormalCreature(e)) picked.Add(e);
            if (picked.Count == 2) return (picked[0], picked[1]);
        }
        foreach (var e in Content.Templates.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            if (picked.Any(x => x.Id == e.Id)) continue;
            if ((e.Name.StartsWith("Enemy_Vukah_", StringComparison.Ordinal) || e.Name.StartsWith("Animal_", StringComparison.Ordinal)) && NormalCreature(e))
                picked.Add(e);
            if (picked.Count == 2) return (picked[0], picked[1]);
        }
        throw new InvalidOperationException($"could not find two normal-range creature templates (found {picked.Count})");
    }

    private async Task Run(EntityId bot)
    {
        GameDataEntry? farTemplate = null;
        try
        {
            var peerEntities = BindPeerEntities();
            var (far, twin) = PickTemplates();
            farTemplate = far;
            var botPlayer = Players.Find(bot) ?? throw new InvalidOperationException("bot player record not found");
            var botPeer = Players.Diagnostics.RawSlot(botPlayer.Slot)?.Peer ?? 0u;
            if (botPeer == 0) throw new InvalidOperationException("bot peer handle is 0");
            var farOrig = far.Original("farCulling").Bool;
            var twinOrig = twin.Original("farCulling").Bool;

            far.Set("farCulling", true);
            await Steps(5);

            var baseline = peerEntities(botPeer);
            Say("SETUP", new JsonObject
            {
                ["far_name"] = far.Name,
                ["twin_name"] = twin.Name,
                ["far_orig"] = farOrig,
                ["twin_orig"] = twinOrig,
                ["far_enabled"] = far.Get("farCulling").Bool,
                ["twin_enabled"] = twin.Get("farCulling").Bool,
                ["bot_peer"] = botPeer,
                ["baseline_entities"] = baseline?.Length ?? -1,
            });

            foreach (var d in new[] { 60, 150, 195, 205 })
                await ProbePair("enabled", d, bot, botPeer, far.Name, twin.Name, peerEntities);

            var resetOk = far.Reset("farCulling");
            await Steps(5);

            Say("REVERT", new JsonObject
            {
                ["reset_ok"] = resetOk,
                ["far_after"] = far.Get("farCulling").Bool,
                ["twin_after"] = twin.Get("farCulling").Bool,
            });

            foreach (var d in new[] { 60, 150 })
                await ProbePair("reverted", d, bot, botPeer, far.Name, twin.Name, peerEntities);

            Log.Info("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new JsonObject { ["why"] = $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}" });
        }
        finally
        {
            try { farTemplate?.Reset("farCulling"); } catch { /* best-effort cleanup */ }
        }
    }

    private static WorldPosition PlaceAt(WorldPosition origin, double dx, double dz)
    {
        var probeY = origin.Y + 2;
        try
        {
            var g = Queries.GroundBelow(new WorldPosition(origin.X + dx, origin.Y + 12, origin.Z + dz), 24);
            if (g.Ok && g.Hit is { } hit && Math.Abs(hit.Position.Y - origin.Y) <= 12)
                probeY = hit.Position.Y + 0.5;
        }
        catch (Exception)
        {
            // Terrain may not be streamed at 195-205 m; fall back to origin.Y + 2.
        }
        return new WorldPosition(origin.X + dx, probeY, origin.Z + dz);
    }

    private async Task ProbePair(string phase, int dist, EntityId bot, uint botPeer, string farName, string twinName,
        Func<uint, (uint Entity, uint CreateTick)[]?> peerEntities)
    {
        var origin = World.Position(bot) ?? throw new InvalidOperationException("bot has no position");
        var opts = new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "far-range-lab" };
        var farPos = PlaceAt(origin, dist, -1.5);
        var twinPos = PlaceAt(origin, dist, 1.5);

        EntityId farEnt = EntityId.None, twinEnt = EntityId.None;
        try
        {
            farEnt = await Spawn.Entity(farName, farPos, 0, opts);
            twinEnt = await Spawn.Entity(twinName, twinPos, 0, opts);

            bool farRelevant = false, twinRelevant = false;
            int lastCount = -1;
            for (var i = 0; i < 45; i++)
            {
                await Steps(1);
                var list = peerEntities(botPeer);
                if (list is null) continue;
                lastCount = list.Length;
                foreach (var (entity, _) in list)
                {
                    if (entity == farEnt.Value) farRelevant = true;
                    else if (entity == twinEnt.Value) twinRelevant = true;
                }
            }

            var botNow = World.Position(bot) ?? origin;
            Say("PROBE", new JsonObject
            {
                ["phase"] = phase,
                ["distance"] = dist,
                ["peer_count"] = lastCount,
                ["far"] = Snapshot(farEnt, botNow, farRelevant),
                ["twin"] = Snapshot(twinEnt, botNow, twinRelevant),
            });
        }
        finally
        {
            if (!farEnt.IsNone && World.Exists(farEnt)) Spawn.Destroy(farEnt);
            if (!twinEnt.IsNone && World.Exists(twinEnt)) Spawn.Destroy(twinEnt);
            await Steps(5);
        }
    }

    private static JsonObject Snapshot(EntityId e, WorldPosition origin, bool relevant)
    {
        var exists = World.Exists(e);
        var pos = exists ? World.Position(e) : null;
        double? distXz = pos is { } p ? Math.Round(Math.Sqrt((p.X - origin.X) * (p.X - origin.X) + (p.Z - origin.Z) * (p.Z - origin.Z)), 2) : null;
        double? dist3d = pos is { } q ? Math.Round(origin.DistanceTo(q), 2) : null;
        return new JsonObject
        {
            ["entity"] = e.Value,
            ["exists"] = exists,
            ["relevant"] = relevant,
            ["dist_xz"] = distXz,
            ["dist_3d"] = dist3d,
        };
    }
}
