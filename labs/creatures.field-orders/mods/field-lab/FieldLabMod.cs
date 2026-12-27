// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Kiln;

namespace FieldLab;

public sealed class FieldLabMod : Mod
{
    // The step-clock meadow is at about 766 m. Cast from 30 m above the approach.
    private static readonly WorldPosition Meadow = new(3845.25, 770, 1480.25);
    private static readonly SpawnOptions Temporary = new() { Tag = "field-lab", Flags = SpawnFlags.Transient };
    private readonly List<EntityRef> _made = [];

    public override void OnLoad() => Commands.Register("field", c =>
    {
        if (!c.Source.IsPlayer) return;
        c.Reply("started");
        _ = Run(c.Source.Player, c.Args.Count == 1 && c.Args[0] == "look");
    });

    private async Task Wait(int n)
    {
        for (int i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private void Note(string kind, object row) => Log.Info($"field-lab: {kind} {JsonSerializer.Serialize(row)}");

    private static WorldPosition Ground(WorldPosition p)
    {
        var ray = Queries.GroundBelow(p with { Y = p.Y + 30 }, 70);
        if (ray.Hit is not { Position: var hit }) throw new InvalidOperationException($"no ground at {p}");
        return hit with { Y = hit.Y + 0.4 };
    }

    private async Task Run(EntityId player, bool look)
    {
        try
        {
            await Build.Load(Build.BoxAround(Meadow, 55, 45, 55));
            // Add the base after the fight so it cannot change the enemy's behaviour.
            if (!look)
            {
                var home = Ground(Meadow);
                await Teleport.To(player, home, new TeleportOptions { FindGround = true });
                await Wait(90);
                var p = World.Position(player) ?? throw new InvalidOperationException("bot left");
                Note("HOME", new { distance = p.DistanceTo(home) });
                await Pickup(player, p);
                await Hear(player, p);
                await Circle(player, p);
                await FoundBase(home);
            }
            await CheckBase(player, look);
            Log.Info("field-lab: DONE");
        }
        catch (Exception e) { Log.Info($"field-lab: FAILED {e}"); }
        finally
        {
            foreach (var e in _made) if (e.IsAlive) Spawn.Destroy(e.Id);
            _made.Clear();
        }
    }

    private async Task FoundBase(WorldPosition home)
    {
        static bool IsBase(GameDataEntry t)
        {
            try { return t.GetJson("BaseIdComponent") != null; }
            catch (KeyNotFoundException) { return false; }
        }
        var altar = Content.Templates.Where(t => t.Name.Contains("Altar", StringComparison.OrdinalIgnoreCase) && IsBase(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal).First();
        var e = Build.PlaceProp(altar.Guid, home, options: new BuildOptions
            { Journal = false, Flags = BuildFlags.InBases | BuildFlags.AllowAltars });
        for (var n = 0; n < 600 && !Build.Bases.Any(b => b.Altar == e && !b.Abandoned); n++) await Wait(1);
    }

    private async Task CheckBase(EntityId player, bool look)
    {
        for (var n = 0; n < 600 && !Build.Bases.Any(b => !b.Abandoned && World.Position(b.Altar) != null); n++)
            await Wait(1);
        var center = World.Position(Build.Bases.Single(b => !b.Abandoned).Altar)
            ?? throw new InvalidOperationException("no altar at the rollback site");
        var cell = Build.CellOf(center);
        var chest = Content.Templates.Get("Prop_Decoration_T1_Storage_24")!.Guid;
        // An untouched chest on the other side must survive. A missing prop table cannot pass.
        var witness = center with { Z = center.Z - 5 };
        if (!look)
        {
            Build.PlaceProp(chest, witness, options: new BuildOptions { Journal = false, Flags = BuildFlags.InBases });
            await Wait(30);
        }
        Note("SITE", new { cell.X, cell.Y, cell.Z, witness = Chests(chest, witness) });
        foreach (var conflict in new[] { false, true })
        {
            var side = conflict ? -1 : 1;
            var a = new CellBox(cell.X + side * 8, cell.Y + 6, cell.Z, 1, 1, 1);
            var b = a with { X = a.X + side * 6 };
            var at = center with { X = center.X + side * 3, Z = center.Z + 5 };
            if (look)
            {
                var first = (await Build.ReadAsync(a))[0];
                var second = (await Build.ReadAsync(b))[0];
                await Wait(1);
                Note(conflict ? "KEEP" : "RESTORE", new { a = first.Raw, b = second.Raw, chests = Chests(chest, at) });
            }
            else await Rollback(a, b, chest, at, player, conflict);
        }
    }

    private static int Chests(Guid chest, WorldPosition at) =>
        Build.Props(Build.BoxAround(at, 1, 1, 1), PropFilter.All).Count(prop => prop.Template == chest);

    private async Task Rollback(CellBox a, CellBox b, Guid chest, WorldPosition at, EntityId player, bool conflict)
    {
        var originalA = (await Build.ReadAsync(a))[0];
        var originalB = (await Build.ReadAsync(b))[0];
        await Wait(1);
        var opts = new BuildOptions { Journal = true, Actor = player, Flags = BuildFlags.InBases };
        using var group = Build.BeginTransaction(opts);
        var first = await Build.WriteAsync(a, [Voxel.Of(2)], group.Options);
        var second = await Build.WriteAsync(b, [Voxel.Of(3)], group.Options);
        await Wait(1);
        var prior = Chests(chest, at);
        var id = Build.PlaceProp(chest, at, options: group.Options);
        await Wait(30);
        var present = !id.IsNone && Build.Prop(id)?.Template == chest && Chests(chest, at) == 1;
        var separate = new BuildOptions { Journal = false, Actor = player, Flags = BuildFlags.InBases };
        if (conflict) await Build.WriteAsync(b, [Voxel.Of(4)], separate);
        await Wait(1);
        var writtenA = (await Build.ReadAsync(a))[0];
        var writtenB = (await Build.ReadAsync(b))[0];
        await Wait(1);
        var undone = await group.Rollback();
        await Wait(30);
        var readA = (await Build.ReadAsync(a))[0];
        var readB = (await Build.ReadAsync(b))[0];
        await Wait(1);
        Note(conflict ? "KEEP" : "RESTORE", new
        {
            changed = first.CellsChanged + second.CellsChanged,
            prior, present, removed = undone?.PropsRemoved, chests = Chests(chest, at),
            placed = writtenA.Raw == Voxel.Of(2).Raw && writtenB.Raw == Voxel.Of(conflict ? (byte)4 : (byte)3).Raw,
            restored = undone?.CellsRestored, kept = undone?.CellsKept, reason = undone?.Reason,
            a = readA.Raw, b = readB.Raw, oldA = originalA.Raw, oldB = originalB.Raw, other = Voxel.Of(4).Raw,
            journal = Build.History(group.Owner).Count
        });
    }

    private async Task Pickup(EntityId player, WorldPosition p)
    {
        var item = Items.Lookup("Material_T1_Wood_Logs") ?? throw new InvalidOperationException("no logs");
        var drop = EntityId.None;
        var collected = 0;
        using var listen = Events.On<LootEvent>(e =>
        {
            if (e.GameCollected && e.Guest == player && e.Host == drop) collected++;
        });
        PlayerStates.SetAutoCollect(player, false);
        await Wait(3);
        var blocked = PlayerStates.AutoCollectOf(player);
        drop = await Spawn.Item(item.Id.Value, 2, p, options: Temporary);
        var loose = EntityRef.Of(drop);
        _made.Add(loose);
        await Wait(120);
        var stayed = loose.IsAlive;
        var prior = collected;
        PlayerStates.ReleaseAutoCollect(player);
        await Wait(3);
        var released = PlayerStates.AutoCollectOf(player);
        // A bot has no settings menu. Turn the option on explicitly for the pickup.
        PlayerStates.SetAutoCollect(player, true);
        for (int i = 0; i < 300 && collected == 0; i++) await Wait(1);
        PlayerStates.ReleaseAutoCollect(player);
        await Wait(10);
        Note("PICKUP", new { item = item.Id.Value, stayed, prior, blocked = blocked is { Held: true, On: false },
            released = released is { Held: false }, collected, gone = !loose.IsAlive });
    }

    private async Task<EntityRef> Ready(EntityId e)
    {
        for (int i = 0; i < 240; i++)
        {
            await Wait(1);
            if (World.Exists(e) && Creatures.Of(e).State is not (EnemyState.Invalid or EnemyState.Start or EnemyState.Spawning))
            {
                var now = EntityRef.Of(e);
                _made.Add(now);
                return now;
            }
        }
        throw new InvalidOperationException($"creature {e} did not become ready");
    }

    private async Task Hear(EntityId player, WorldPosition p)
    {
        var point = Ground(p with { Z = p.Z + 33 });
        var a = await Ready(await Spawn.Entity("Enemy_Vukah_Melee", Ground(point with { X = p.X + 8 }), options: Temporary));
        var b = await Ready(await Spawn.Entity("Enemy_Vukah_Melee", Ground(point with { X = p.X - 40 }), options: Temporary));
        var near = Creatures.Of(a.Id);
        var far = Creatures.Of(b.Id);
        var clean = near.LastNoise is null && far.LastNoise is null;
        var states = new List<string>();
        using var listen = Events.On<CreatureStateEvent>(e =>
        {
            if (e.Entity == a.Id) states.Add($"{e.Condition}/{e.To}");
        });
        var d1 = World.Position(a.Id)?.DistanceTo(point);
        var d2 = World.Position(b.Id)?.DistanceTo(point);
        Creatures.MakeNoise(point, 15, source: player);
        CreatureNoiseInfo? heard = null;
        bool outside = false, farReacted = false;
        for (int i = 0; i < 120; i++)
        {
            await Wait(1);
            // The position can arrive a step before the AI turns and records a source.
            if (near.LastNoise is { } sample && heard?.Source != player) heard = sample;
            outside |= far.LastNoise is not null;
            farReacted |= far.State is EnemyState.Investigate or EnemyState.ReactToNoise or EnemyState.Combat;
        }
        Creatures.MakeNoise(point, 25, source: a.Id);
        await Wait(5);
        Note("HEARD", new { clean, d1, d2, states, outside, farReacted, distance = heard?.Position.DistanceTo(point),
            source = heard?.Source == player, latest = heard?.IsLatestSuspicion,
            self = near.LastNoise?.Source == a.Id, both = a.IsAlive && b.IsAlive });

        var clock = Stopwatch.StartNew();
        var all = Queries.EntitiesInSphere(point, 50);
        var first = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var subset = Queries.EntitiesInSphereWith("Movement", point, 50);
        Note("QUERIES", new { first, second = clock.Elapsed.TotalMilliseconds,
            complete = all.Ok && subset.Ok && !all.Truncated && !subset.Truncated,
            total = all.Total, moving = subset.Total, extra = subset.Entities.Except(all.Entities).Count(),
            included = subset.Entities.Contains(a.Id) && subset.Entities.Contains(b.Id) });

        // One pair per tick so the measurement itself does not stall the AI.
        var elapsed = new double[2];
        var completePairs = 0;
        var leaks = 0;
        for (var i = 0; i < 100; i++)
        {
            await Wait(1);
            clock.Restart();
            var nearby = Queries.EntitiesInSphere(point, 30);
            elapsed[0] += clock.Elapsed.TotalMilliseconds;
            clock.Restart();
            var bodies = Queries.EntitiesInSphereWith("Movement", point, 30);
            elapsed[1] += clock.Elapsed.TotalMilliseconds;
            if (nearby.Ok && bodies.Ok && !nearby.Truncated && !bodies.Truncated) completePairs++;
            leaks += bodies.Entities.Except(nearby.Entities).Count();
        }
        Note("COST", new { completePairs, leaks, allMs = elapsed[0], bodiesMs = elapsed[1] });

        CreatureAttackSpeed.Set(a, 2);
        var fast = CreatureAttackSpeed.Get(a);
        CreatureAttackSpeed.Set(a, 0.5);
        var slow = CreatureAttackSpeed.Get(a);
        CreatureAttackSpeed.Clear(a);
        var normal = CreatureAttackSpeed.Get(a);
        Spawn.Destroy(a.Id);
        Spawn.Destroy(b.Id);
        await Wait(12);
        Note("GONE", new { fast, slow, normal, alive = a.IsAlive || b.IsAlive,
            clip = ActorAnimations.TimeOf(a.Id).Status.ToString() });
    }

    private async Task Circle(EntityId player, WorldPosition p)
    {
        var dragon = await Ready(await Spawn.Entity(new Guid("2a96cb70-4c58-42d9-82b1-2b3163ca0502"),
            Ground(p with { X = p.X + 28 }), options: Temporary));
        var creature = Creatures.Of(dragon.Id);
        for (var t = 0; t < 120 && Creatures.FootingOf(dragon.Id) != BodyFooting.Standing; t++) await Wait(1);
        Note("GROUND", new { standing = Creatures.FootingOf(dragon.Id) == BodyFooting.Standing });
        var life = Combat.GetHealth(player)?.Current;
        int hits = 0;
        // Keep this first-level probe alive through the release test. Count only applied damage.
        using var limit = Events.On<EntityHurtEvent>(e =>
        {
            if (e.Target == player && e.Amount > 1 && (e.Attacker == dragon.Id || e.Source == dragon.Id)) e.Amount = 1;
        });
        using var count = Events.On<EntityDamagedEvent>(e =>
        {
            if (e.Target == player && e.Amount > 0 && (e.Attacker == dragon.Id || e.Source == dragon.Id)) hits++;
        });
        var order = creature.Circle(CircleOrder.Of(p) with
            { Radius = 40, Height = 25, HoldFire = true, Direction = CircleDirection.Left });
        for (int i = 0; i < 20; i++)
        {
            await Wait(60);
            var s = creature.Circling;
            var at = World.Position(dragon.Id) ?? throw new InvalidOperationException("dragon gone");
            Note("TURN", new { i, ok = order.Ok, reason = order.Reason, phase = s?.Phase.ToString(),
                state = s?.State.ToString(), detail = s?.Detail, flying = s?.Flying, hold = s?.HoldingFire,
                mine = s?.Mine, radius = (at with { Y = p.Y }).DistanceTo(p), height = at.Y - p.Y,
                x = at.X - p.X, z = at.Z - p.Z, hits, hp = Combat.GetHealth(player)?.Current, life });
        }
        var follow = creature.Circle(CircleOrder.Of(player) with { Radius = 20, Height = 10 });
        var before = World.Position(player);
        await Teleport.To(player, Ground(p with { X = p.X + 7 }), new TeleportOptions { FindGround = true });
        await Wait(120);
        var now = creature.Circling;
        var target = World.Position(player)!.Value;
        bool fought = false;
        for (var t = 0; t < 1200 && (!fought || hits == 0); t++)
        {
            fought |= creature.Circling?.Phase == CirclePhase.Fighting && creature.Target == player;
            await Wait(1);
        }
        var damageHits = hits;
        var peace = creature.Circle(CircleOrder.Of(player) with { Radius = 20, Height = 10, HoldFire = true });
        await Wait(120);
        var silent = creature.Circling;
        var stop = creature.StopCircling();
        int resumeTicks = 0;
        while (resumeTicks < 120 && creature.Target != player)
        {
            await Wait(1);
            resumeTicks++;
        }
        await Wait(1);
        var released = creature.Circling;
        Note("FIGHT", new { fought, damageHits, held = peace.Ok && silent is { HoldingFire: true, Mine: true }
            && silent.Phase != CirclePhase.Fighting, resumeTicks, resumed = creature.Target == player });
        var hover = creature.FlyTo(p with { Y = p.Y + 15 });
        await Wait(120);
        var hoverState = creature.Circling;
        Note("FOLLOW", new { ok = follow.Ok, around = now?.Around == player,
            moved = before?.DistanceTo(target), error = now?.Center.DistanceTo(target),
            phase = now?.Phase.ToString(), stop, released = released is { Mine: false },
            hover = hover.Ok, radius = hoverState?.Radius, flying = hoverState?.Flying });
        creature.StopCircling();
        var ask = CreatureControl.Acquire(dragon, ControlRole.PetFollow, CreatureControl.NewRequestId());
        string result = ask.Reason ?? "";
        bool active = false;
        if (ask.Ok)
        {
            var granted = await CreatureControl.WaitActive(ask.Lease, 5);
            active = granted.Ok;
            if (active && CreatureControl.Inspect(ask.Lease) is { } grant)
            {
                var takeoff = CreatureControl.StartFlight(grant, new FlightProfile(24, 8, 30, float.PositiveInfinity));
                await Wait(120);
                var drive = CreatureControl.DriveFlight(grant, Vector3.UnitX, Vector3.UnitX);
                result = $"{takeoff.Result}/{drive}/{CreatureControl.InspectFlight(grant).Phase}";
            }
            else result = granted.Reason ?? "";
            await CreatureControl.Release(ask.Lease);
        }
        Note("CONTROL", new { acquired = ask.Ok, active, result, alive = dragon.IsAlive });
        var final = creature.Circle(CircleOrder.Of(player) with { HoldFire = true });
        await Wait(12);
        var owned = creature.Circling?.Mine == true;
        Spawn.Destroy(dragon.Id);
        await Wait(12);
        Note("REMOVED", new { ordered = final.Ok && owned, gone = !dragon.IsAlive, empty = creature.Circling is null });
    }
}
