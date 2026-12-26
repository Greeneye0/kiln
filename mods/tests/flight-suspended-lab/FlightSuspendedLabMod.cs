// SPDX-License-Identifier: MIT
// Automated bot-runnable lab probe for Part 2: ReadFlight / FlightPhaseChangedEvent / DriveFlightVelocity when the
// server holds a flying body still because every player is horizontally far (~268 m+ along the ground, while 400 m
// straight up still moves).
//
// Runs automatically once a player or lab bot joins the server (no human-typed admin command required), and prints
// PASS / FAIL lines plus a final summary: "flight-suspended-lab done: N PASS, M FAIL".
// Interactive commands also work from player chat or server console:
//   /flight-probe run | spawn | status | far | high | back | cleanup
using System.Diagnostics;
using System.Numerics;
using Kiln;

namespace FlightSuspendedLab;

public sealed class FlightSuspendedLabMod : Mod
{
    private const string Tag = "flight-suspended-lab";
    private const string FlyerTemplate = "Enemy_Vulture_Hover_Roaming_Coldheights";
    private const float CircleSpeedMps = 20f;
    private const float CircleRadiusM = 60f;

    private EntityRef _flyer;
    private ControlLeaseId _lease;
    private WorldPosition _center;
    private WorldPosition _homePlayerPos;
    private double _angle;
    private FlightResult _lastDriveResult = FlightResult.NotStarted;
    private FlightReading _lastReading;
    private FlightState _lastInspect;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickSec;
    private readonly Queue<(double Sec, WorldPosition Pos)> _history = new();
    private readonly List<(FlightPhase Before, FlightPhase After)> _phaseEdges = [];
    private IDisposable? _phaseSub;
    private IDisposable? _startSub;
    private double _measuredMps;
    private bool _active;
    private bool _waiting;
    private bool _autoStarted;
    private bool _phase4SawSuspended;
    private int _oldCallerDriveDrops;
    private int _pass, _fail;

    public override void OnLoad()
    {
        Commands.Register("flight-probe", OnCommand,
            usage: "<run|spawn|status|far|high|back|cleanup>",
            description: "Flight suspended lab probe");
        _phaseSub = Events.On<FlightPhaseChangedEvent>(e =>
        {
            if (_lease != default && e.Lease == _lease)
            {
                _phaseEdges.Add((e.Before, e.After));
                if (e.After == FlightPhase.Suspended) _phase4SawSuspended = true;
                Log.Info($"{Tag}: EVENT phase {e.Before} -> {e.After} step={e.Step}");
            }
        });
        Context.Tick.Pre += OnTick;
        Log.Info($"{Tag}: ready (auto-runs when a player/bot joins; or /flight-probe run|spawn|status|far|high|back|cleanup)");
        _startSub = Events.On<ServerStartedEvent>(_ => StartAutoWait());
        if (Mods.Side == ModSide.Server || Lifecycle.IsServerRunning)
            StartAutoWait();
    }

    private void StartAutoWait()
    {
        if (_waiting || _autoStarted) return;
        _waiting = true;
        _ = WaitForPlayerAndRunAsync();
    }

    public override void OnUnload()
    {
        Context.Tick.Pre -= OnTick;
        _startSub?.Dispose();
        _startSub = null;
        _phaseSub?.Dispose();
        _phaseSub = null;
        Cleanup();
    }

    private void Check(bool ok, string what)
    {
        if (ok) _pass++;
        else _fail++;
        Log.Info($"{Tag}: {(ok ? "PASS" : "FAIL")} {what}");
    }

    private static EntityId ResolvePlayer(CommandContext ctx)
    {
        if (ctx.Source.IsPlayer && !ctx.Source.Player.IsNone) return ctx.Source.Player;
        foreach (var p in Players.All)
            if (p.InGame && !p.Entity.IsNone && World.Position(p.Entity) is not null)
                return p.Entity;
        return EntityId.None;
    }

    private static EntityId FindFirstPlayer()
    {
        foreach (var p in Players.All)
            if (p.InGame && !p.Entity.IsNone && World.Position(p.Entity) is not null)
                return p.Entity;
        return EntityId.None;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task WaitForPlayerAndRunAsync()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 300)
            {
                if (_autoStarted) return;
                if (Spawn.WorldRunning && !FindFirstPlayer().IsNone)
                {
                    _autoStarted = true;
                    await Steps(180);  // let the bot/player settle for ~3 s
                    var player = FindFirstPlayer();
                    if (!player.IsNone) await RunAutomatedTrialAsync(player);
                    return;
                }
                await Steps(30);
            }
        }
        catch (Exception ex)
        {
            Log.Info($"{Tag}: FAIL WaitForPlayerAndRunAsync threw: {ex}");
        }
    }

    private async Task RunAutomatedTrialAsync(EntityId player)
    {
        _pass = 0;
        _fail = 0;
        _oldCallerDriveDrops = 0;
        _phaseEdges.Clear();
        Log.Info($"{Tag}: starting automated trial with player {player.Value}");
        try
        {
            // Phase 1: +150 m straight above player -> Airborne / Accepted and moving.
            var ok = await SpawnAsync(player, 150.0);
            Check(ok, "spawn flyer 150 m above player and enter hover flight");
            if (!ok) return;

            var airborne = await WaitUntil(() =>
                _lastReading.Phase == FlightPhase.Airborne &&
                _lastReading.Result == FlightResult.Accepted &&
                _measuredMps > 5.0, maxSteps: 360);
            Check(airborne, $"phase 1 (+150 m): Airborne/Accepted and moving ({FormatStatus(player)})");

            // Phase 2: teleport player 280 m horizontally aside -> Suspended / NotReady, velocity 0, actual ~0,
            // InspectFlight still Airborne/Accepted, DriveFlightVelocity still Accepted (old-style caller stays healthy).
            var farDest = new WorldPosition(_homePlayerPos.X + 280.0, _homePlayerPos.Y + 5.0, _homePlayerPos.Z);
            await Teleport.To(player, farDest);
            await Context.Scheduler.NextTick();
            var suspended = await WaitUntil(() => _lastReading.Phase == FlightPhase.Suspended, maxSteps: 480);
            if (suspended) await Steps(120);  // wait 2 s so 1 s displacement window settles to ~0
            Check(suspended, $"phase 2 (280 m horizontal): entered FlightPhase.Suspended ({FormatStatus(player)})");
            Check(_lastReading.Result == FlightResult.NotReady,
                $"phase 2: ReadFlight.Result is NotReady (got {_lastReading.Result})");
            Check(_lastReading.Velocity == Vector3.Zero && _lastReading.CommandedVelocity == Vector3.Zero,
                $"phase 2: ReadFlight Velocity & CommandedVelocity are zero (vel={_lastReading.Velocity}, cmd={_lastReading.CommandedVelocity})");
            Check(_measuredMps < 0.5,
                $"phase 2: server really holds body still (actualVel={_measuredMps:F2} m/s < 0.5)");
            Check(_lastInspect.Phase == FlightPhase.Airborne && _lastInspect.Result == FlightResult.Accepted,
                $"phase 2: InspectFlight stays stable Airborne/Accepted (got {_lastInspect.Phase}/{_lastInspect.Result})");
            Check(_oldCallerDriveDrops == 0,
                $"phase 2: DriveFlightVelocity stayed Accepted every step for callers made before mod API 0.2.80 (non-Accepted={_oldCallerDriveDrops})");
            Check(_phaseEdges.Contains((FlightPhase.Airborne, FlightPhase.Suspended)),
                "phase 2: FlightPhaseChangedEvent saw Airborne -> Suspended");

            // Phase 3: teleport player back -> resumes Airborne / Accepted at full speed without re-acquiring.
            await Teleport.To(player, _homePlayerPos);
            await Context.Scheduler.NextTick();
            var resumed = await WaitUntil(() =>
                _lastReading.Phase == FlightPhase.Airborne &&
                _lastReading.Result == FlightResult.Accepted &&
                _lastReading.Velocity.Length() > 10.0 &&
                _measuredMps > 10.0, maxSteps: 480);
            Check(resumed, $"phase 3 (return near): resumed Airborne/Accepted at full speed ({FormatStatus(player)})");
            Check(_phaseEdges.Contains((FlightPhase.Suspended, FlightPhase.Airborne)),
                "phase 3: FlightPhaseChangedEvent saw Suspended -> Airborne");

            // Phase 4: control — 400 m straight up (0 m horizontal) must NOT suspend.
            _phase4SawSuspended = false;
            var highOk = await SpawnAsync(player, 400.0);
            Check(highOk, "phase 4: spawn flyer 400 m straight above player");
            if (highOk)
            {
                var highMoving = await WaitUntil(() =>
                    _lastReading.Phase == FlightPhase.Airborne &&
                    _lastReading.Result == FlightResult.Accepted &&
                    _lastReading.Velocity.Length() > 10.0 &&
                    _measuredMps > 10.0, maxSteps: 420);
                if (highMoving) await Steps(60);  // hold steady briefly to ensure it never flips to Suspended
                Check(highMoving && !_phase4SawSuspended && _lastReading.Phase == FlightPhase.Airborne,
                    $"phase 4 (+400 m vertical control): stays Airborne/Accepted without suspending ({FormatStatus(player)})");
            }
        }
        catch (Exception ex)
        {
            Check(false, $"exception during automated trial: {ex}");
        }
        finally
        {
            Cleanup();
            Log.Info($"{Tag} done: {_pass} PASS, {_fail} FAIL");
        }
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

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "status";
        var player = ResolvePlayer(ctx);
        switch (verb)
        {
            case "run":
                if (player.IsNone) { ctx.Reply("no in-game player available"); return; }
                _autoStarted = true;
                _ = RunAutomatedTrialAsync(player);
                ctx.Reply($"running automated trial with player {player.Value}...");
                break;
            case "spawn":
                _ = SpawnAsync(player, 150.0);
                ctx.Reply("spawning flying creature 150 m above player...");
                break;
            case "high":
                _ = SpawnAsync(player, 400.0);
                ctx.Reply("spawning flying creature 400 m straight above player...");
                break;
            case "far":
                if (!player.IsNone && World.Position(player) is { } p)
                {
                    if (_homePlayerPos == default) _homePlayerPos = p;
                    var dest = new WorldPosition(_homePlayerPos.X + 280.0, _homePlayerPos.Y + 5.0, _homePlayerPos.Z);
                    _ = Teleport.To(player, dest);
                    ctx.Reply("teleporting player 280 m horizontally aside; check /flight-probe status after 2 s");
                }
                else
                    ctx.Reply("no player position available");
                break;
            case "back":
                if (!player.IsNone && _homePlayerPos != default)
                {
                    _ = Teleport.To(player, _homePlayerPos);
                    ctx.Reply("teleporting player back; check /flight-probe status after 2 s");
                }
                else
                    ctx.Reply("no saved player position");
                break;
            case "cleanup":
                Cleanup();
                ctx.Reply("cleaned up");
                break;
            default:
                ctx.Reply(FormatStatus(player));
                break;
        }
    }

    private async Task<bool> SpawnAsync(EntityId playerId, double heightAbovePlayer)
    {
        try
        {
            Cleanup();
            if (playerId.IsNone || World.Position(playerId) is not { } p)
            {
                Log.Info($"{Tag}: FAIL no player position");
                return false;
            }
            _homePlayerPos = p;
            _center = new WorldPosition(p.X, p.Y + heightAbovePlayer, p.Z);
            var startPos = new WorldPosition(_center.X + CircleRadiusM, _center.Y, _center.Z);
            _flyer = EntityRef.Of(await Spawn.Entity(FlyerTemplate, startPos, 0f,
                new SpawnOptions { Tag = Tag, Flags = SpawnFlags.Transient | SpawnFlags.NoTrack }));
            await Context.Scheduler.NextTick();
            if (!_flyer.HasSerial)
            {
                Log.Info($"{Tag}: FAIL could not spawn {FlyerTemplate}");
                return false;
            }
            var req = CreatureControl.Acquire(_flyer, ControlRole.PetFollow, CreatureControl.NewRequestId());
            if (!req.Ok)
            {
                Log.Info($"{Tag}: FAIL acquire refused: {req.Reason}");
                return false;
            }
            _lease = req.Lease;
            var granted = await CreatureControl.WaitActive(_lease, 5.0);
            await Context.Scheduler.NextTick();
            if (!granted.Ok)
            {
                Log.Info($"{Tag}: FAIL lease did not activate: {granted.Reason}");
                return false;
            }
            var snap = CreatureControl.Inspect(_lease);
            if (snap is null || !snap.CanDrive)
            {
                Log.Info($"{Tag}: FAIL no driving snapshot");
                return false;
            }
            var profile = new FlightProfile(CircleSpeedMps, 10f, 30f, float.PositiveInfinity);
            var takeOff = CreatureControl.TakeOff(snap, new FlightTakeOff { Mode = FlightMode.Hover, Profile = profile });
            Log.Info($"{Tag}: INFO spawned {_flyer.Id} at +{heightAbovePlayer:F0} m, TakeOff={takeOff.Phase}/{takeOff.Result}");
            if (takeOff.Result != FlightResult.Accepted)
            {
                Log.Info($"{Tag}: FAIL takeoff refused at +{heightAbovePlayer:F0} m: {takeOff.Phase}/{takeOff.Result}");
                return false;
            }
            _angle = 0;
            _lastTickSec = _clock.Elapsed.TotalSeconds;
            _active = true;
            return true;
        }
        catch (Exception ex)
        {
            Log.Info($"{Tag}: FAIL exception in SpawnAsync: {ex.Message}");
            return false;
        }
    }

    private void OnTick(in TickInfo tick)
    {
        if (!_active || _lease == default) return;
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
                var dx = pos.X - oldest.Pos.X;
                var dy = pos.Y - oldest.Pos.Y;
                var dz = pos.Z - oldest.Pos.Z;
                _measuredMps = Math.Sqrt(dx * dx + dy * dy + dz * dz) / dt;
            }
        }

        _angle += (CircleSpeedMps / CircleRadiusM) * stepDt;
        var tx = (float)(-Math.Sin(_angle));
        var tz = (float)Math.Cos(_angle);
        var dir = new Vector3(tx, 0f, tz);
        _lastDriveResult = CreatureControl.DriveFlightVelocity(snap, new FlightVelocity(dir * CircleSpeedMps, dir));
        if (_lastDriveResult != FlightResult.Accepted)
            _oldCallerDriveDrops++;
    }

    private string FormatStatus(EntityId player)
    {
        if (!_active) return $"{Tag}: inactive";
        var hdist = double.NaN;
        var vdist = double.NaN;
        if (!player.IsNone && World.Position(player) is { } p && World.Position(_flyer.Id) is { } f)
        {
            hdist = double.Hypot(f.X - p.X, f.Z - p.Z);
            vdist = f.Y - p.Y;
        }
        var readSpeed = _lastReading.Velocity.Length();
        var line = $"{Tag}: phase={_lastReading.Phase} result={_lastReading.Result} drive={_lastDriveResult} " +
                   $"inspect={_lastInspect.Phase}/{_lastInspect.Result} readVel={readSpeed:F2} m/s actualVel={_measuredMps:F2} m/s " +
                   $"hdist={hdist:F1} m vdist={vdist:F1} m";
        Log.Info(line);
        return line;
    }

    private void Cleanup()
    {
        _active = false;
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
