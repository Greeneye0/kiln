// SPDX-License-Identifier: MIT
// Lab probe for creatures.bodies (mod API 0.2.80 / 33.37):
//   1. Moves the calling bot out of the Cinder Vault onto loaded overworld ground.
//   2. Tests Queries.EntitiesInSphereWith vs Queries.EntitiesInSphere (filter, exclude, unknown component, distance order).
//   3. Tests Queries.RayUsage (per-owner shared ray budget of the last finished step, and reset on a quiet step).
//   4. Tests Creatures.FootingOf / CreatureRef.Footing (Standing on player & enemy, Unknown on villager/None/destroyed, InAir on flyer).
//   5. Tests CreatureRef.TopSpeed (get/set/0/null/Reset, negative & NaN rejection preserving prior value, SpeedFactor, non-creature).
//   6. Tests FlightVelocity.StayOnGround + FlightReading.Walk (descends from height to ground, follows terrain, clears when dropped).
//   7. Tests FlightPhase.Suspended (280 m horizontal hold -> Suspended/NotReady/zero velocity/InspectFlight stable/Drive accepted/events,
//      return -> resumes Airborne, +400 m vertical control stays Airborne).
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace BodiesLab;

public sealed class BodiesLabMod : Mod
{
    private const string GroundCreature = "Enemy_Vukah_Melee";
    private const string FlyerTemplate = "Enemy_Vulture_Hover_Roaming_Coldheights";
    private const string Townsfolk = "8f86c68d-363a-4c6f-91c9-91c35056bbeb";
    private static readonly WorldPosition Plateau = new(3024.25, 903.0, 1548.25);

    private const float CircleSpeedMps = 20f;
    private const float CircleRadiusM = 60f;

    private bool _running;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Active flight driver (shared between StayOnGround probe and Suspended probe, one at a time).
    private enum DriveKind { None, WalkGround, Circle }
    private DriveKind _drive = DriveKind.None;
    private EntityRef _flyer;
    private ControlLeaseId _lease;
    private Vector3 _walkVel = new(4f, 0f, 0f);
    private bool _walkStayOnGround = true;
    private double _angle;
    private double _lastTickSec;
    private FlightReading _lastReading;
    private FlightState _lastInspect;
    private FlightResult _lastDriveResult;
    private int _driveDrops;
    private readonly Queue<(double Sec, WorldPosition Pos)> _history = new();
    private double _measuredMps;
    private readonly List<(FlightPhase Before, FlightPhase After)> _phaseEdges = [];
    private bool _sawSuspendedThisFlight;
    private IDisposable? _phaseSub;

    public override void OnLoad()
    {
        Commands.Register("bodiesprobe", OnCommand,
            permission: CommandPermission.Everyone,
            description: "Run the creatures.bodies probe on the calling player");
        _phaseSub = Events.On<FlightPhaseChangedEvent>(e =>
        {
            if (_lease != default && e.Lease == _lease)
            {
                _phaseEdges.Add((e.Before, e.After));
                if (e.After == FlightPhase.Suspended) _sawSuspendedThisFlight = true;
            }
        });
        Context.Tick.Pre += OnTick;
    }

    public override void OnUnload()
    {
        Context.Tick.Pre -= OnTick;
        _phaseSub?.Dispose();
        _phaseSub = null;
        ReleaseFlyer();
    }

    private void Tell(string kind, JsonObject payload) =>
        Log.Info($"bodies-lab: {kind} {payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false })}");

    private void OnCommand(CommandContext ctx)
    {
        if (_running) { ctx.Reply("already running"); return; }
        var player = ResolvePlayer(ctx);
        if (player.IsNone) { ctx.Reply("no player"); Log.Info("bodies-lab: FAILED no player"); return; }
        _running = true;
        ctx.Reply("bodies-lab started");
        _ = Run(player);
    }

    private static EntityId ResolvePlayer(CommandContext ctx)
    {
        if (ctx.Source.IsPlayer && !ctx.Source.Player.IsNone) return ctx.Source.Player;
        foreach (var p in Players.All)
            if (p.InGame && !p.Entity.IsNone && World.Position(p.Entity) is not null)
                return p.Entity;
        return EntityId.None;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task<bool> WaitUntil(Func<bool> predicate, int maxSteps)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (predicate()) return true;
            await Context.Scheduler.NextTick();
        }
        return predicate();
    }

    private static double Flat(WorldPosition a, WorldPosition b) =>
        double.Hypot(a.X - b.X, a.Z - b.Z);

    private static WorldPosition PickOpenPlace(WorldPosition start)
    {
        var vault = World.Find("PlayerSpawnPoint")
            .Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == 0)
            .Select(e => World.Position(e))
            .Where(p => p is not null)
            .Select(p => p!.Value)
            .OrderBy(p => p.X)
            .FirstOrDefault();
        var anchor = vault == default ? start : vault;
        var save = World.Find("PlayerSpawnPoint")
            .Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == 1)
            .Select(e => World.Position(e))
            .Where(p => p is not null)
            .Select(p => p!.Value)
            .Where(p => Flat(p, anchor) > 400.0)
            .OrderBy(p => Flat(p, anchor))
            .FirstOrDefault();
        return save == default ? Plateau : save with { X = save.X + 12.0 };
    }

    private async Task Run(EntityId player)
    {
        EntityId enemy = EntityId.None;
        EntityId villager = EntityId.None;
        EntityId prop = EntityId.None;
        try
        {
            var start = World.Position(player) ?? throw new InvalidOperationException("player has no position");
            var openTarget = PickOpenPlace(start);
            var tp = await Teleport.To(player, openTarget, new TeleportOptions { FindGround = true });
            await Steps(120);

            WorldPosition home = World.Position(player) ?? openTarget;
            bool groundOk = false;
            double groundY = home.Y;
            for (var i = 0; i < 240; i++)
            {
                home = World.Position(player) ?? openTarget;
                var r = Queries.GroundBelow(new WorldPosition(home.X, home.Y + 4.0, home.Z), 16.0);
                if (r.Ok && r.Hit is { } hit)
                {
                    groundOk = true;
                    groundY = hit.Position.Y;
                    break;
                }
                await Steps(2);
            }
            Tell("OPEN_GROUND", new JsonObject
            {
                ["moved"] = tp.Moved,
                ["x"] = Math.Round(home.X, 2),
                ["y"] = Math.Round(home.Y, 2),
                ["z"] = Math.Round(home.Z, 2),
                ["ground_ok"] = groundOk,
                ["ground_y"] = Math.Round(groundY, 2),
            });

            // Wait for player to be grounded before footing checks.
            await WaitUntil(() => Creatures.FootingOf(player) == BodyFooting.Standing, 120);

            // Spawn ground creature on loaded terrain 5 m from Ada.
            var enemyPos = new WorldPosition(home.X + 5.0, groundY + 0.5, home.Z);
            if (Queries.GroundBelow(new WorldPosition(enemyPos.X, home.Y + 8.0, enemyPos.Z), 20.0) is { Ok: true, Hit: { } eg })
                enemyPos = new WorldPosition(enemyPos.X, eg.Position.Y + 0.25, enemyPos.Z);
            enemy = await Spawn.Entity(GroundCreature, enemyPos, 0f,
                new SpawnOptions { Tag = "bodies-lab", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
            await Steps(30);
            await WaitUntil(() => Creatures.FootingOf(enemy) == BodyFooting.Standing, 120);

            // 1. Queries.EntitiesInSphereWith vs Queries.EntitiesInSphere
            ProbeSphereWith(player, enemy, home);

            // 2. Queries.RayUsage
            await ProbeRayUsage(home);

            // 3. Footing on standing player, standing enemy, villager (Unknown), None (Unknown)
            var playerFooting = Creatures.FootingOf(player);
            var enemyFooting = Creatures.FootingOf(enemy);
            var enemyRefFooting = Creatures.Of(enemy).Footing;
            var noneFooting = Creatures.FootingOf(EntityId.None);

            var vilPos = new WorldPosition(home.X - 4.0, groundY + 0.25, home.Z);
            villager = await Spawn.Entity(new Guid(Townsfolk), vilPos, 0f,
                new SpawnOptions { Tag = "bodies-lab", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
            await Steps(25);
            var villagerFooting = Creatures.FootingOf(villager);
            if (Spawn.Exists(villager)) Spawn.Destroy(villager);
            villager = EntityId.None;

            // 4. CreatureRef.TopSpeed
            var nonCreature = World.Find("PlayerSpawnPoint").FirstOrDefault();
            if (nonCreature.IsNone)
            {
                prop = await Spawn.Entity("Prop_Decoration_T1_Storage_24",
                    new WorldPosition(home.X, groundY + 0.2, home.Z + 4.0), 0f,
                    new SpawnOptions { Tag = "bodies-lab", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
                await Steps(10);
                nonCreature = prop;
            }
            var propFooting = Creatures.FootingOf(nonCreature);
            ProbeTopSpeed(enemy, nonCreature);

            // Destroy ground creature and verify FootingOf returns Unknown.
            Spawn.Destroy(enemy);
            await Steps(10);
            var destroyedFooting = Creatures.FootingOf(enemy);
            enemy = EntityId.None;

            // 5. FlightVelocity.StayOnGround + FlightReading.Walk (also captures flyer's InAir footing!)
            var flyerFooting = await ProbeWalkFlight(home, groundY);

            Tell("FOOTING", new JsonObject
            {
                ["player"] = playerFooting.ToString(),
                ["enemy"] = enemyFooting.ToString(),
                ["enemy_ref"] = enemyRefFooting.ToString(),
                ["flyer"] = flyerFooting.ToString(),
                ["villager"] = villagerFooting.ToString(),
                ["prop"] = propFooting.ToString(),
                ["none"] = noneFooting.ToString(),
                ["destroyed"] = destroyedFooting.ToString(),
            });

            // 6. FlightPhase.Suspended (+150 m airborne -> 280 m horizontal Suspended -> return resumes -> +400 m control)
            await ProbeSuspendedFlight(player, home);

            Log.Info("bodies-lab: DONE");
        }
        catch (Exception ex)
        {
            Log.Info($"bodies-lab: FAILED {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            ReleaseFlyer();
            if (!enemy.IsNone && Spawn.Exists(enemy)) try { Spawn.Destroy(enemy); } catch { }
            if (!villager.IsNone && Spawn.Exists(villager)) try { Spawn.Destroy(villager); } catch { }
            if (!prop.IsNone && Spawn.Exists(prop)) try { Spawn.Destroy(prop); } catch { }
            _running = false;
        }
    }

    private void ProbeSphereWith(EntityId player, EntityId enemy, WorldPosition center)
    {
        var all = Queries.EntitiesInSphere(center, 25.0);
        var enemies = Queries.EntitiesInSphereWith("NetworkEnemy", center, 25.0);
        var enemiesEx = Queries.EntitiesInSphereWith("NetworkEnemy", center, 25.0, exclude: enemy);
        var players = Queries.EntitiesInSphereWith("PlayerInput", center, 25.0);
        var unknown = Queries.EntitiesInSphereWith("KilnNoSuchComponent_3337", center, 25.0);

        bool sorted = true;
        double prevDist = -1;
        foreach (var e in enemies.Entities)
        {
            if (World.Position(e) is { } p)
            {
                var d = p.DistanceTo(center);
                if (d < prevDist - 1e-3) { sorted = false; break; }
                prevDist = d;
            }
        }

        Tell("SPHERE_WITH", new JsonObject
        {
            ["all_ok"] = all.Ok,
            ["all_count"] = all.Entities.Count,
            ["enemies_ok"] = enemies.Ok,
            ["enemies_count"] = enemies.Entities.Count,
            ["enemies_has_enemy"] = enemies.Entities.Contains(enemy),
            ["enemies_has_player"] = enemies.Entities.Contains(player),
            ["enemies_sorted"] = sorted,
            ["exclude_omitted"] = enemiesEx.Ok && !enemiesEx.Entities.Contains(enemy),
            ["players_has_player"] = players.Ok && players.Entities.Contains(player),
            ["players_has_enemy"] = players.Entities.Contains(enemy),
            ["unknown_ok"] = unknown.Ok,
            ["unknown_count"] = unknown.Entities.Count,
        });
    }

    private async Task ProbeRayUsage(WorldPosition home)
    {
        // Let two quiet steps pass so no prior rays from bodies-lab linger.
        await Steps(2);
        var before = Queries.RayUsage();
        var beforeStep = before?.Step ?? 0;

        // Cast 4 ground rays in one server step, then read Queries.RayUsage() on the next step.
        const int asked = 4;
        int groundHits = 0;
        for (var i = 0; i < asked; i++)
        {
            var r = Queries.GroundBelow(new WorldPosition(home.X + i * 0.6, home.Y + 4.0, home.Z), 16.0);
            if (r.Ok && r.Hit is not null) groundHits++;
        }

        await Context.Scheduler.NextTick();
        var after = Queries.RayUsage();
        var own = after?.Users.FirstOrDefault(u => u.Mod == "bodies-lab");

        // Two quiet steps later, our mod's rays in the last finished step must be 0.
        await Steps(2);
        var quietAfter = Queries.RayUsage();
        var quietOwn = quietAfter?.Users.FirstOrDefault(u => u.Mod == "bodies-lab");

        Tell("RAY_USAGE", new JsonObject
        {
            ["asked"] = asked,
            ["ground_hits"] = groundHits,
            ["before_step"] = (long)beforeStep,
            ["after_ok"] = after is not null,
            ["after_step"] = (long)(after?.Step ?? 0),
            ["step_advanced"] = after is not null && after.Step > beforeStep,
            ["max_rays"] = after?.MaxRays ?? 0,
            ["max_us"] = Math.Round(after?.MaxTime.TotalMicroseconds ?? 0, 1),
            ["total_rays"] = after?.Rays ?? 0,
            ["own_found"] = own is not null,
            ["own_name"] = own?.DisplayName ?? "",
            ["own_rays"] = own?.Rays ?? 0,
            ["own_refused"] = own?.Refused ?? 0,
            ["own_total"] = (own?.Rays ?? 0) + (own?.Refused ?? 0),
            ["quiet_after_rays"] = quietOwn?.Rays ?? 0,
        });
    }

    private void ProbeTopSpeed(EntityId enemy, EntityId nonCreature)
    {
        var c = Creatures.Of(enemy);
        var initialNull = c.TopSpeed is null;

        c.TopSpeed = 12.5f;
        var afterSet = c.TopSpeed;
        bool setOk = afterSet is { } v1 && MathF.Abs(v1 - 12.5f) < 0.01f;

        bool negThrew = false;
        try { c.TopSpeed = -1f; } catch (ArgumentOutOfRangeException) { negThrew = true; }

        bool nanThrew = false;
        try { c.TopSpeed = float.NaN; } catch (ArgumentOutOfRangeException) { nanThrew = true; }

        bool keptAfterInvalid = c.TopSpeed is { } v2 && MathF.Abs(v2 - 12.5f) < 0.01f;

        c.SpeedFactor = 1.5f;
        bool withFactorOk = c.TopSpeed is { } v3 && MathF.Abs(v3 - 12.5f) < 0.01f && MathF.Abs(c.SpeedFactor - 1.5f) < 0.01f;

        c.TopSpeed = 0f;
        bool zeroOk = c.TopSpeed is { } v4 && MathF.Abs(v4) < 0.01f;

        c.TopSpeed = null;
        bool nullCleared = c.TopSpeed is null;

        c.TopSpeed = 18.0f;
        c.Reset();
        bool resetCleared = c.TopSpeed is null && MathF.Abs(c.SpeedFactor - 1.0f) < 0.01f;

        bool nonCreatureThrew = false;
        if (!nonCreature.IsNone)
        {
            try { Creatures.Of(nonCreature).TopSpeed = 5f; }
            catch (NotSupportedException) { nonCreatureThrew = true; }
        }

        Tell("TOP_SPEED", new JsonObject
        {
            ["initial_null"] = initialNull,
            ["set_ok"] = setOk,
            ["neg_threw"] = negThrew,
            ["nan_threw"] = nanThrew,
            ["kept_after_invalid"] = keptAfterInvalid,
            ["with_factor_ok"] = withFactorOk,
            ["zero_ok"] = zeroOk,
            ["null_cleared"] = nullCleared,
            ["reset_cleared"] = resetCleared,
            ["non_creature_threw"] = nonCreatureThrew,
        });
    }

    private async Task<BodyFooting> ProbeWalkFlight(WorldPosition home, double groundY)
    {
        BodyFooting flyerFooting = BodyFooting.Unknown;
        var startAt = new WorldPosition(home.X + 8.0, groundY + 6.0, home.Z);
        var ok = await SpawnAndTakeOff(startAt, 14f);
        if (!ok)
        {
            Tell("WALK_FLIGHT", new JsonObject { ["spawned"] = false });
            return flyerFooting;
        }

        await WaitUntil(() => _lastReading.Phase == FlightPhase.Airborne, 180);
        flyerFooting = Creatures.FootingOf(_flyer.Id);

        // Start driving horizontally with StayOnGround = true from +6 m above ground.
        var originPos = World.Position(_flyer.Id) ?? startAt;
        _walkVel = new Vector3(4f, 0f, 0f);
        _walkStayOnGround = true;
        _drive = DriveKind.WalkGround;

        bool sawComingDown = false;
        bool sawOnGround = false;
        int onGroundSteps = 0;
        double maxHoriz = 0;
        FlightWalk lastWalk = FlightWalk.None;
        Vector3[] dirs = [new(4f, 0f, 0f), new(-4f, 0f, 0f), new(0f, 0f, 4f), new(0f, 0f, -4f)];
        int dirIndex = 0;

        for (var i = 0; i < 300; i++)
        {
            await Context.Scheduler.NextTick();
            var w = _lastReading.Walk;
            lastWalk = w;
            if (w == FlightWalk.ComingDown) sawComingDown = true;
            if (w == FlightWalk.OnGround) { sawOnGround = true; onGroundSteps++; }
            else if (w is FlightWalk.Ledge or FlightWalk.TooSteep or FlightWalk.Water)
            {
                // Terrain edge in this direction: try another cardinal direction.
                dirIndex = (dirIndex + 1) % dirs.Length;
                _walkVel = dirs[dirIndex];
            }
            if (World.Position(_flyer.Id) is { } cur)
            {
                var d = Flat(cur, originPos);
                if (d > maxHoriz) maxHoriz = d;
            }
            if (sawComingDown && sawOnGround && onGroundSteps >= 15 && maxHoriz > 1.5) break;
        }

        // Control: drop StayOnGround -> Walk must return to FlightWalk.None.
        _walkStayOnGround = false;
        _walkVel = Vector3.Zero;
        await Steps(4);
        var walkCleared = _lastReading.Walk == FlightWalk.None;

        ReleaseFlyer();
        Tell("WALK_FLIGHT", new JsonObject
        {
            ["spawned"] = true,
            ["flyer_footing"] = flyerFooting.ToString(),
            ["saw_coming_down"] = sawComingDown,
            ["saw_on_ground"] = sawOnGround,
            ["on_ground_steps"] = onGroundSteps,
            ["last_walk"] = lastWalk.ToString(),
            ["moved_horiz"] = Math.Round(maxHoriz, 2),
            ["walk_cleared"] = walkCleared,
        });
        return flyerFooting;
    }

    private async Task ProbeSuspendedFlight(EntityId player, WorldPosition home)
    {
        // Phase 1: +150 m above Ada, circling at 20 m/s -> Airborne/Accepted and moving.
        var ok1 = await SpawnAndTakeOff(new WorldPosition(home.X + CircleRadiusM, home.Y + 150.0, home.Z), CircleSpeedMps);
        _drive = ok1 ? DriveKind.Circle : DriveKind.None;

        var p1Airborne = ok1 && await WaitUntil(() =>
            _lastReading.Phase == FlightPhase.Airborne &&
            _lastReading.Result == FlightResult.Accepted &&
            _measuredMps > 5.0, 360);
        var p1ActualMps = _measuredMps;

        // Phase 2: move Ada 700 m horizontally aside (past the 258-620 m world-square unload boundary) ->
        // Suspended/NotReady, zero vel, InspectFlight stable, Drive accepted.
        var farDest = new WorldPosition(home.X + 700.0, home.Y + 5.0, home.Z);
        await Teleport.To(player, farDest);
        await Context.Scheduler.NextTick();
        var farPos = World.Position(player) ?? farDest;
        var flyerPosFar = World.Position(_flyer.Id) ?? home;
        var farHdist = Flat(farPos, flyerPosFar);

        var p2Suspended = p1Airborne && await WaitUntil(() => _lastReading.Phase == FlightPhase.Suspended, 480);
        if (p2Suspended) await Steps(120);
        var p2NotReady = _lastReading.Result == FlightResult.NotReady;
        var p2ZeroVel = _lastReading.Velocity == Vector3.Zero && _lastReading.CommandedVelocity == Vector3.Zero;
        var p2ActualMps = _measuredMps;
        var p2InspectAirborne = _lastInspect.Phase == FlightPhase.Airborne && _lastInspect.Result == FlightResult.Accepted;
        var p2DriveDrops = _driveDrops;
        var evToSuspended = _phaseEdges.Contains((FlightPhase.Airborne, FlightPhase.Suspended));

        // Phase 3: move Ada back -> resumes Airborne/Accepted at full speed without re-acquiring.
        await Teleport.To(player, home, new TeleportOptions { FindGround = true });
        await Context.Scheduler.NextTick();
        var p3Resumed = p2Suspended && await WaitUntil(() =>
            _lastReading.Phase == FlightPhase.Airborne &&
            _lastReading.Result == FlightResult.Accepted &&
            _lastReading.Velocity.Length() > 5.0 &&
            _measuredMps > 5.0, 480);
        if (p3Resumed) await Steps(45);
        var p3ActualMps = _measuredMps;
        var evToAirborne = _phaseEdges.Contains((FlightPhase.Suspended, FlightPhase.Airborne));

        ReleaseFlyer();

        // Phase 4: control — +400 m straight up (0 m horizontal) must NOT suspend.
        var ok4 = await SpawnAndTakeOff(new WorldPosition(home.X + CircleRadiusM, home.Y + 400.0, home.Z), CircleSpeedMps);
        _drive = ok4 ? DriveKind.Circle : DriveKind.None;
        var p4Moving = ok4 && await WaitUntil(() =>
            _lastReading.Phase == FlightPhase.Airborne &&
            _lastReading.Result == FlightResult.Accepted &&
            _lastReading.Velocity.Length() > 5.0 &&
            _measuredMps > 5.0, 420);
        if (p4Moving) await Steps(60);
        var p4HighOk = p4Moving && _lastReading.Phase == FlightPhase.Airborne;
        var p4SawSuspended = _sawSuspendedThisFlight;

        ReleaseFlyer();

        Tell("SUSPENDED_FLIGHT", new JsonObject
        {
            ["p1_airborne"] = p1Airborne,
            ["p1_actual_mps"] = Math.Round(p1ActualMps, 2),
            ["far_hdist"] = Math.Round(farHdist, 1),
            ["p2_suspended"] = p2Suspended,
            ["p2_not_ready"] = p2NotReady,
            ["p2_zero_vel"] = p2ZeroVel,
            ["p2_actual_mps"] = Math.Round(p2ActualMps, 2),
            ["p2_inspect_airborne"] = p2InspectAirborne,
            ["p2_drive_drops"] = p2DriveDrops,
            ["ev_to_suspended"] = evToSuspended,
            ["p3_resumed"] = p3Resumed,
            ["p3_actual_mps"] = Math.Round(p3ActualMps, 2),
            ["ev_to_airborne"] = evToAirborne,
            ["p4_high_ok"] = p4HighOk,
            ["p4_saw_suspended"] = p4SawSuspended,
        });
    }

    private async Task<bool> SpawnAndTakeOff(WorldPosition at, float speedMps)
    {
        ReleaseFlyer();
        _flyer = EntityRef.Of(await Spawn.Entity(FlyerTemplate, at, 0f,
            new SpawnOptions { Tag = "bodies-lab", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack }));
        await Context.Scheduler.NextTick();
        if (!_flyer.HasSerial) return false;

        var req = CreatureControl.Acquire(_flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
        if (!req.Ok) return false;
        _lease = req.Lease;
        var granted = await CreatureControl.WaitActive(_lease, 5.0);
        await Context.Scheduler.NextTick();
        if (!granted.Ok) return false;

        var snap = CreatureControl.Inspect(_lease);
        if (snap is null || !snap.CanDrive) return false;

        var profile = new FlightProfile(speedMps, 10f, 30f, float.PositiveInfinity);
        var takeOff = CreatureControl.TakeOff(snap, new FlightTakeOff { Mode = FlightMode.Hover, Profile = profile });
        if (takeOff.Result != FlightResult.Accepted) return false;

        _angle = 0;
        _driveDrops = 0;
        _sawSuspendedThisFlight = false;
        _phaseEdges.Clear();
        _history.Clear();
        _measuredMps = 0;
        _lastTickSec = _clock.Elapsed.TotalSeconds;
        return true;
    }

    private void OnTick(in TickInfo tick)
    {
        if (_lease == default || !_flyer.HasSerial) return;
        var snap = CreatureControl.Inspect(_lease);
        if (snap is null || !snap.CanDrive) return;

        var nowSec = _clock.Elapsed.TotalSeconds;
        var stepDt = Math.Clamp(nowSec - _lastTickSec, 0.001, 0.25);
        _lastTickSec = nowSec;

        _lastReading = CreatureControl.ReadFlight(snap);
        _lastInspect = CreatureControl.InspectFlight(snap);

        if (World.Position(_flyer.Id) is { } pos)
        {
            _history.Enqueue((nowSec, pos));
            while (_history.Count > 1 && nowSec - _history.Peek().Sec > 1.0)
                _history.Dequeue();
            var oldest = _history.Peek();
            var dt = nowSec - oldest.Sec;
            if (dt >= 0.45)
            {
                double dx = pos.X - oldest.Pos.X, dy = pos.Y - oldest.Pos.Y, dz = pos.Z - oldest.Pos.Z;
                _measuredMps = Math.Sqrt(dx * dx + dy * dy + dz * dz) / dt;
            }
        }

        if (_drive == DriveKind.WalkGround)
        {
            var look = _walkVel.LengthSquared() > 1e-4f ? Vector3.Normalize(_walkVel) : Vector3.UnitX;
            _lastDriveResult = CreatureControl.DriveFlightVelocity(snap,
                new FlightVelocity(_walkVel, look) { StayOnGround = _walkStayOnGround });
        }
        else if (_drive == DriveKind.Circle)
        {
            _angle += (CircleSpeedMps / CircleRadiusM) * stepDt;
            var dir = new Vector3((float)(-Math.Sin(_angle)), 0f, (float)Math.Cos(_angle));
            _lastDriveResult = CreatureControl.DriveFlightVelocity(snap, new FlightVelocity(dir * CircleSpeedMps, dir));
            if (_lastDriveResult != FlightResult.Accepted) _driveDrops++;
        }
    }

    private void ReleaseFlyer()
    {
        _drive = DriveKind.None;
        _history.Clear();
        _measuredMps = 0;
        if (_lease != default)
        {
            try { _ = CreatureControl.Release(_lease); } catch { }
            _lease = default;
        }
        if (_flyer.HasSerial)
        {
            try { Spawn.DestroyIfAlive(_flyer); } catch { }
            _flyer = default;
        }
    }
}
