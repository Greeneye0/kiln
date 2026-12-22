// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.Admin;

/// <summary>Serves external admin tools (file bridge) and the Kiln Launcher (KAP/1 over TCP on 127.0.0.1) from
/// inside the server, with one op table. Ops are added per Kiln service as they become available on this build;
/// unavailable ones answer with a clear error instead of failing silently.</summary>
public sealed class AdminMod : Mod
{
    private const int PollEverySteps = 2;    // ~80 ms
    private const long StateEveryMs = 1000;  // the state (state.json, KAP's "state" topic), by the clock: a hosted world steps ~47 times a second

    /// <summary>state.json on a client's hosted world while no tool used the file bridge in the last
    /// <see cref="BridgeActiveMs"/> (0.2.0-dev.32.37): the owner's hosted world under Wine. Each state.json write is a new
    /// file and a rename over the old one; on a busy disk that took 1 to 2.3 s, and every tick hitch over 0.8 s of the session
    /// ("kiln gc pacing took 1341 ms", "kiln blocks statuses took 1510 ms") ended within 20 ms of one: under Wine
    /// wineserver does a file's create and rename, one request at a time, and the world's tick waited for it at its next
    /// request (a GC's thread suspension). The Kiln Launcher reads the state over KAP, which still gets it every second, and
    /// takes a file bridge as served while its state.json is at most 10 s old (crates/kiln-manage admin/bridge.rs alive) and
    /// drops a file link after 15 s without a new one: 8 s keeps both. A tool that asks something at least every
    /// <see cref="BridgeActiveMs"/> (Emberwatch's status once a minute) gets one a second. A dedicated server's state.json
    /// stays at one a second.</summary>
    internal const long IdleHostedStateEveryMs = 8_000, BridgeActiveMs = 90_000;

    private long _nextState, _lastFileState = long.MinValue / 2;
    private Bridge _bridge = null!;
    private TcpAdmin? _tcp;
    private ulong _step;
    private readonly MetricsSampler _metrics = new();
    private bool _postOn;
    private RestartController? _restart;
    private GameRestartHost? _restartHost;

    public override void OnLoad()
    {
        var config = ReadConfig();
        _bridge = new Bridge(ResolveDirectory(config), Log);
        _bridge.EnsureDirectories();
        if (_bridge.ForeignState() is { } age)
        {
            Log.Warn($"another admin mod writes {Path.Combine(_bridge.Directory, "state.json")} too (last {age:0.0} s ago, not in Kiln.Admin's form). " +
                "Each request in that folder is answered by whichever of the two reads it first, and state.json changes between their two forms. " +
                "With Kiln's ShroudForge support this is usually the Emberwatch Lua mod (mods/emberwatch-admin), whose work Kiln.Admin does: " +
                "remove that mod, or give Kiln.Admin a folder of its own with \"bridge\" in kiln/data/kiln-admin/config.json. " +
                "The Kiln Launcher is not affected (it talks to Kiln.Admin over KAP).");
        }
        _bridge.Register("ping", _ => new JsonObject { ["pong"] = true, ["clock"] = _step / 24.5, ["kiln"] = Game.KilnVersion });
        _bridge.Register("status", _ => Status());
        Ops.DataDirectory = Context.DataDirectory;
        Ops.ModDirectory = Context.Info.Directory;
        Ops.UpdatesCancel = new CancellationTokenSource();
        Ops.TickScheduler = Context.Scheduler;  // the writes after a guard request hop onto the tick thread (OpsTick.cs)
        Ops.AdminVersion = Context.Info.Version;
        Ops.LoadedAt = Environment.TickCount64;
        Ops.RegisterAll(_bridge, Log);
        Ops.RegisterAdmin(_bridge, Log);
        Ops.RegisterCreaturesSafe(_bridge, Log);
        Ops.RegisterGameDataSafe(_bridge, Log);
        Ops.RegisterBuildSafe(_bridge, Log);
        Ops.RegisterAltars(_bridge, Log);
        Ops.RegisterProgressionSafe(_bridge, Log);
        Ops.RegisterKnowledgeSafe(_bridge, Log);
        Ops.RegisterQuestsSafe(_bridge, Log);
        Ops.RegisterWorldStatusSafe(_bridge, Log);
        Ops.RegisterStatsSafe(_bridge, Log);   // server_stats (Ops.Stats.cs)
        Ops.RegisterTallySafe(_bridge, Log);   // combat_tally and the "tally" topic (Ops.Tally.cs)
        Ops.RegisterRulesSafe(_bridge, Log);
        Ops.RegisterItemEditsSafe(_bridge, Log);
        Ops.RegisterReplicationSafe(_bridge, Log);
        Ops.RegisterProtectSafe(_bridge, Log);  // teams, PvP, /team, bases, protected objects, chest labels (Ops.Protect.cs)
        Ops.RegisterRaysSafe(Context.Tick, Context.Scheduler, Log);  // /rays: the shared ray budget's use (Ops.Rays.cs)
        _restartHost = new GameRestartHost(Log, Context.DataDirectory);
        if (GameRestartHost.DeleteMarker(_restartHost.MarkerPath, Log)) Log.Info($"removed a leftover {Ops.RestartMarker} (kilnctl did not take it)");
        var dataDir = Context.DataDirectory;
        _restart = new RestartController(_restartHost, () => RestartSupport.FromEnvironment(dataDir));
        Ops.RegisterRestart(_bridge, Log, _restart);
        Ops.RegisterLogin(_bridge, Log, new LoginTokens(() => Environment.TickCount64));
        Ops.RegisterSupervisor(_bridge, Log, dataDir);
        StartTcp(config);
        Context.Tick.Pre += OnPre;
        Log.Info($"file bridge at {_bridge.Directory}; ops: {string.Join(", ", _bridge.OpNames)}");
    }

    public override void OnUnload()
    {
        Context.Tick.Pre -= OnPre;
        Ops.TallyUnload(Log);  // stops counting, writes tally.json
        if (_postOn) Context.Tick.Post -= OnPost;
        Ops.CreaturesUnload();  // the spawners' and raids' creatures go
        Ops.ProtectUnload();
        Ops.ZoneEffectsUnload();  // calm zones' shelters end
        if (_restart is { Busy: true, Stopping: false })
        {
            Log.Warn("restart dropped: Kiln.Admin unloads before the countdown and the save were over");
            _restartHost?.Abandon();
        }
        var reason = _restart?.Stopping == true ? "restart" : Lifecycle.Phase == ServerPhase.Stopping ? "shutdown" : "unload";
        _tcp?.Stop(reason);
        _tcp = null;
        Ops.UpdatesCancel.Cancel();  // a staging copy in progress stops (its .stage-* folder is removed)
        Ops.Tcp = null;
        _bridge.Abandon();
        _bridge.Dispose();  // the file bridge's I/O thread writes what it has and ends
    }

    private void OnPre(in TickInfo tick)
    {
        _step = tick.Step;
        // the metrics topic: only while some KAP connection is subscribed (then also a Post handler for the step time)
        var wants = _tcp?.WantsMetrics == true;
        if (wants != _postOn)
        {
            if (wants) Context.Tick.Post += OnPost;
            else Context.Tick.Post -= OnPost;
            _postOn = wants;
        }
        if (wants || _metrics.Running)
            if (_metrics.Pre(wants, tick.WallDeltaMs, Stopwatch.GetTimestamp(), PlayerCount) is { } window) _tcp?.OfferMetrics(window);
        Ops.TallyStep(Environment.TickCount64, Log);  // the 5-minute write and the "tally" push
        _restart?.Tick();
        Ops.CreaturesStep();  // spawners and raids, about once a second (Ops.Creatures.cs)
        Ops.ProtectStep(tick.Step);  // PvP groups every 10 steps, bases and locked objects every 125 (Ops.Protect.cs)
        Ops.GodCheck();
        _tcp?.Drain();
        if (tick.Step % PollEverySteps == 0) _bridge.Poll();
        var now = Environment.TickCount64;
        if (now >= _nextState)
        {
            _nextState = now + StateEveryMs;
            var text = Bridge.Serialize(State());
            if (StateFileDue(Mods.Side == ModSide.Client, now, _lastFileState, _bridge.LastRequestAt))
            {
                _bridge.WriteStateText(text);
                _lastFileState = now;
            }
            _tcp?.PushState(text);
        }
    }

    private void OnPost(in TickInfo tick) => _metrics.Post(Stopwatch.GetTimestamp());

    /// <summary>Whether this second's state also goes to state.json: always on a dedicated server; on a client's hosted world
    /// while a tool used the file bridge in the last <see cref="BridgeActiveMs"/>, else every <see cref="IdleHostedStateEveryMs"/>.</summary>
    internal static bool StateFileDue(bool hosted, long now, long lastFileState, long lastRequest) =>
        !hosted || now - lastRequest < BridgeActiveMs || now - lastFileState >= IdleHostedStateEveryMs;

    private static int PlayerCount() => Players.Available ? Players.All.Count(p => p.InGame) : -1;

    /// <summary>KAP/1: <c>"tcp": {"enabled": true, "port": 0}</c> (the default). Port 0: the server's query port number
    /// on TCP, then +1000 ... +9000, then any free port; endpoint.json says which one it got. The control port
    /// (<c>KILN_CONTROL_PORT</c>, control-port.md section 7) is never a candidate: its daemon holds that number on TCP
    /// 0.0.0.0, which a 127.0.0.1 listener cannot share. A fixed <c>tcp.port</c> is used as it is.</summary>
    private void StartTcp(JsonObject? config)
    {
        var tcp = config?["tcp"] as JsonObject;
        if (tcp?["enabled"] is JsonValue en && en.TryGetValue<bool>(out var enabled) && !enabled)
        {
            Log.Info("KAP/1 is off (config.json tcp.enabled = false)");
            return;
        }
        var port = tcp?["port"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p is >= 0 and < 65536 ? p : 0;
        var candidates = new List<int>();
        if (port == 0 && QueryPort() is { } q)
        {
            var control = ControlPort(Environment.GetEnvironmentVariable(ControlPortVariable));
            candidates = PortCandidates(q, control);
            if (control is { } c && candidates.Count < 10)
                Log.Info($"KAP/1 leaves port {c} to the control port ({ControlPortVariable})");
        }
        try
        {
            var t = new TcpAdmin(_bridge, Log, Context.DataDirectory, Ops.ServerIdent, Game.KilnVersion, Context.Info.Version)
            {
                RestartInfo = _restart?.Support.ToJson(),
                // asked at every handshake: a launcher's heartbeat can come and go while the server runs
                RestartInfoSource = _restart is { } rc ? () => rc.Support.ToJson() : null,
            };
            if (!t.Start(port, candidates)) return;
            _tcp = t;
            Ops.Tcp = t;
            Log.Info($"KAP/1 on 127.0.0.1:{t.Port} (endpoint {t.EndpointFile}, token {Path.Combine(Context.DataDirectory, AdminToken.FileName)})");
        }
        catch (Exception e)
        {
            Log.Error(e, "KAP/1 listener");
        }
    }

    /// <summary>The environment variable the Docker image's manager and <c>kilnctl run</c> set for the game while the
    /// control port is on.</summary>
    internal const string ControlPortVariable = "KILN_CONTROL_PORT";

    /// <summary><c>KILN_CONTROL_PORT</c>'s port, or null when it is unset or not a port number.</summary>
    internal static int? ControlPort(string? value) =>
        int.TryParse(value?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var c)
        && c is > 0 and < 65536 ? c : null;

    /// <summary>Port 0's candidates: the query port number, then +1000 ... +9000, without the control port's number.</summary>
    internal static List<int> PortCandidates(int queryPort, int? controlPort)
    {
        var list = new List<int>(10);
        for (var i = 0; i < 10; i++)
        {
            var p = queryPort + i * 1000;
            if (p != controlPort) list.Add(p);
        }
        return list;
    }

    private int? QueryPort()
    {
        try
        {
            var cfg = Path.Combine(ServerDirectory(), "enshrouded_server.json");
            if (File.Exists(cfg) && JsonNode.Parse(File.ReadAllText(cfg))?["queryPort"] is JsonValue v && v.TryGetValue<int>(out var q) && q is > 0 and < 56536)
                return q;
        }
        catch (Exception)
        {
        }
        return null;
    }

    private JsonObject Status()
    {
        var features = new JsonObject();
        foreach (var f in new[] { "tick", "tick.wait_jobs", "log.mirror" }) features[f] = Game.HasFeature(f);
        return new JsonObject { ["kiln"] = Game.KilnVersion, ["features"] = features, ["ops"] = new JsonArray([.. _bridge.OpNames.Select(o => (JsonNode)o)]) };
    }

    private JsonObject State()
    {
        var st = new JsonObject { ["clock"] = _step / 24.5, ["kiln"] = Game.KilnVersion, ["ready"] = true };
        Ops.AddState(st);
        return st;
    }

    private JsonObject? ReadConfig()
    {
        var path = Path.Combine(Context.DataDirectory, "config.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            }) as JsonObject;
        }
        catch (JsonException e)
        {
            Log.Warn($"{path}: {e.Message} (using defaults)");
            return null;
        }
    }

    private string ServerDirectory() => Path.GetFullPath(Path.Combine(Context.Info.Directory, "..", "..", ".."));

    /// <summary>Default: the directory external tools expect (&lt;server&gt;/shroudforge/exports/emberwatch);
    /// kiln/data/kiln-admin/config.json {"bridge": "&lt;dir&gt;"} overrides it.</summary>
    private string ResolveDirectory(JsonObject? config)
    {
        if (config?["bridge"] is JsonValue v && v.TryGetValue<string>(out var dir) && dir.Length > 0) return dir;
        return Path.Combine(ServerDirectory(), "shroudforge", "exports", "emberwatch");
    }
}
