// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;
using Kiln;

namespace MoveAlongLab;

public sealed class MoveAlongLabMod : Mod
{
    private const string Enemy = "Enemy_Scavenger_Melee06", Sleeper = "Enemy_AncientConstruct_Modular01_sleep";
    private const string Radius = "roamingSetup.maxRadius";
    private static readonly SpawnOptions Temporary = new() { Flags = SpawnFlags.Transient | SpawnFlags.NoTrack };

    private CreatureMove? _interrupted;

    public override void OnUnload() => Tell("UNLOAD", new { moving = _interrupted is { Ended: false } });

    public override void OnLoad() => Commands.Register("walklab", c =>
    {
        if (!c.Source.IsPlayer) return;
        c.Reply("started");
        _ = Run(c.Source.Player, [.. c.Args]);
    });

    private void Tell(string key, object value) => Log.Info($"move-along-lab: {key} {JsonSerializer.Serialize(value)}");
    private static WorldPosition Here(EntityId e) => World.Position(e) ?? throw new InvalidOperationException($"lost {e}");

    private static WorldPosition Ground(WorldPosition at, double x = 0, double z = 0)
    {
        var ray = Queries.GroundBelow(new(at.X + x, at.Y + 30, at.Z + z), 70);
        if (ray.Hit is not { Position: var p }) throw new InvalidOperationException("no ground");
        return p with { Y = p.Y + 0.4 };
    }

    private async Task Wait(int steps)
    {
        for (var i = 0; i < steps; i++) await Context.Scheduler.NextTick();
    }

    private async Task<CreatureRef> Make(string name, WorldPosition at)
    {
        var id = await Spawn.Entity(name, at, 0, Temporary);
        var c = Creatures.Of(id);
        for (var i = 0; i < 600 && c.State is EnemyState.Spawning or EnemyState.Start; i++) await Wait(1);
        await Wait(30);
        return c;
    }

    private async Task Run(EntityId player, string[] args)
    {
        try
        {
            switch (args[0])
            {
                case "orders":
                    var meadow = new WorldPosition(3845.25, 770, 1480.25);
                    await Build.Load(Build.BoxAround(meadow, 55, 45, 55));
                    await Teleport.To(player, Ground(meadow), new TeleportOptions { FindGround = true });
                    await Wait(90);
                    await Wake(player);
                    await Walk(player);
                    break;
                case "start": await Start(player); break;
                case "check":
                    var body = new EntityRef(new EntityId(uint.Parse(args[1], CultureInfo.InvariantCulture)), ulong.Parse(args[2], CultureInfo.InvariantCulture));
                    var waypoint = new EntityId(uint.Parse(args[3], CultureInfo.InvariantCulture));
                    var c = Creatures.Of(body.Id);
                    var same = body.HasSerial && body.IsAlive;
                    var free = same && c.Move is null && c.Inspect() is { Dead: false } info && info.Guard != waypoint && c.AiEnabled;
                    var radius = same ? c.Ai.GetNumber(Radius) : -1;
                    var lease = false;
                    if (same)
                    {
                        var r = CreatureControl.Acquire(body, ControlRole.EngineGuard, CreatureControl.NewRequestId());
                        lease = r.Ok;
                        if (r.Ok) await CreatureControl.Release(r.Lease);
                        Spawn.DestroyIfAlive(body);
                    }
                    Tell("CHECK", new { same, free, gone = !World.Exists(waypoint), radius, lease });
                    break;
            }
            Log.Info("move-along-lab: DONE");
        }
        catch (Exception ex) { Log.Info($"move-along-lab: FAILED {ex}"); }
    }

    private static bool Fights(CreatureRef c, EntityId player) =>
        c.Target == player && c.State is EnemyState.Combat or EnemyState.ControlledByAttack;

    private async Task Wake(EntityId player)
    {
        var c = await Make(Sleeper, Ground(Here(player), 40));
        var distance = Here(c.Entity).DistanceTo(Here(player));
        for (var i = 0; i < 300 && c.State != EnemyState.Sleep; i++) await Wait(1);
        c.PreferTarget(player, 15);
        for (var i = 0; i < 120 && c.Target != player; i++) await Wait(1);
        var asleep = c.State == EnemyState.Sleep;
        var picked = c.Target == player;
        var changed = false;
        var held = false;
        var fighting = true;
        for (var i = 0; i < 120; i++)
        {
            held |= c.HoldThreat(player).Held;
            if (c.Target == player) changed |= c.Rouse() is { Changed: true, Before: EnemyState.Sleep, After: EnemyState.Combat };
            await Wait(1);
            if (i >= 30) fighting &= Fights(c, player);
        }
        c.ReleaseThreat(player);
        Tell("WAKE", new { asleep, picked, distance, changed, held, fighting });
        Spawn.Destroy(c.Entity);
    }

    private async Task Walk(EntityId player)
    {
        var p = Here(player);
        var c = await Make(Enemy, Ground(p, -15));
        c.PreferTarget(player);
        for (var i = 0; i < 300 && !Fights(c, player); i++) await Wait(1);
        c.ReleaseTarget();
        var started = Fights(c, player);
        var near = Here(c.Entity).DistanceTo(p) < 25;
        var side = Ground(p, -5, 14);
        var behind = Ground(p, 12);
        var m = c.MoveAlong([side, behind], new() { Fights = MoveFights.Resume, TimeLimit = TimeSpan.FromSeconds(60) }).Move!;
        var first = false;
        var last = false;
        var dropped = false;
        while (!m.Ended)
        {
            await Wait(1);
            var at = Here(c.Entity);
            if (m.Next == 1 && at.DistanceTo(side) < 10) first = true;
            if (first && at.DistanceTo(behind) < 10) last = true;
            if (!last && c.Target.IsNone) dropped = true;
        }
        var end = (await m.Completion).ToString();
        var resumed = Fights(c, player);
        Tell("WALK", new { started, near, first, last, dropped, end, resumed });
        Spawn.Destroy(c.Entity);
    }

    private async Task Start(EntityId player)
    {
        var p = Here(player);
        var c = await Make(Enemy, Ground(p, -15));
        var body = EntityRef.Of(c.Entity);
        var radius = c.Ai.GetNumber(Radius);
        var m = c.MoveAlong([Ground(p, 15, 20), Ground(p, 25)], new() { Fights = MoveFights.Drop }).Move!;
        for (var i = 0; i < 300 && !m.Ended && c.Inspect()!.Guard.IsNone; i++) await Wait(1);
        Tell("START", new { body = body.Id.Value, serial = body.Serial, waypoint = c.Inspect()!.Guard.Value,
            moving = !m.Ended && c.Move == m, radius, suppressed = c.Ai.GetNumber(Radius) == 0 });
        _interrupted = m;
        // The new instance inspects and removes this creature after reload.
    }
}
