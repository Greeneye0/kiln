// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwBodies;

public sealed class SwBodiesMod : Mod
{
    private EntityId _creature;

    public override void OnLoad()
    {
        Commands.Register("sw-bodies", OnCommand, usage: "<on|off>", description: "Switch bodies APIs on/off");
    }

    public override void OnUnload() => Cleanup();

    private void Cleanup()
    {
        if (!_creature.IsNone && Spawn.Exists(_creature))
        {
            try { Creatures.Of(_creature).TopSpeed = null; } catch { }
            try { Spawn.Destroy(_creature); } catch { }
        }
        _creature = default;
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        if (verb == "on") _ = TurnOn(ctx);
        else if (verb == "off")
        {
            Cleanup();
            Log.Info($"sw-bodies: OFF {new JsonObject { ["ok"] = true }.ToJsonString()}");
            Log.Info("sw-bodies: DONE");
        }
        else Log.Info($"sw-bodies: FAILED unknown verb '{verb}'");
    }

    private async Task TurnOn(CommandContext ctx)
    {
        try
        {
            Cleanup();
            var player = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player
                : Players.All.FirstOrDefault(x => x.InGame)?.Entity ?? EntityId.None;
            var pos = !player.IsNone && World.Position(player) is { } wp ? wp : new WorldPosition(0, 100, 0);
            _creature = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(pos.X + 3.5, pos.Y, pos.Z + 1.0), 0f,
                new SpawnOptions { Tag = "sw-bodies", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
            for (var i = 0; i < 12; i++) await Context.Scheduler.NextTick();

            var sphere = Queries.EntitiesInSphereWith("Enemy01BehaviorState", pos, 20.0);
            _ = Queries.GroundBelow(new WorldPosition(pos.X, pos.Y + 4.0, pos.Z), 12.0);
            await Context.Scheduler.NextTick();
            var usage = Queries.RayUsage();
            var footing = Creatures.FootingOf(player);
            var c = Creatures.Of(_creature);
            c.TopSpeed = 12.0f;
            var topOk = c.TopSpeed is { } v && MathF.Abs(v - 12.0f) < 0.01f;

            var data = new JsonObject
            {
                ["sphere_ok"] = sphere.Ok && sphere.Entities.Contains(_creature),
                ["ray_usage_ok"] = usage is not null && usage.MaxRays > 0 && usage.Users.Any(u => u.Mod == "sw-bodies"),
                ["footing"] = footing.ToString(),
                ["top_speed_ok"] = topOk,
            };
            Log.Info($"sw-bodies: SWITCHED_ON {data.ToJsonString()}");
            Log.Info("sw-bodies: DONE");
        }
        catch (Exception ex) { Log.Info($"sw-bodies: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
