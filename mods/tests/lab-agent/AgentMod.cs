// SPDX-License-Identifier: MIT
// The lab agent: labbot-test (every op of its control channel) with events and facts. What happens on the server is one
// line in kiln/data/lab-agent/events.jsonl at once, and a script waits for it over the channel instead of sleeping:
//   events {since?, name?}       the events after number `since` (default 0), at most 500: {events, last}; an error when
//                                some of them are no longer kept (the last 18,000 are; events.jsonl has them all)
//   wait {event, where?, count?, since?, within?}   answers as soon as `count` (1) events called `event` (or one of a list
//                                of names), with the fields of `where`, came after number `since` (0): {events, last};
//                                ok false and "timeout" true when they did not within `within` seconds (10, at most 40)
//   mark {name}                  the event `mark`: {step, last}
//   clock                        {step, utc, last}
//   settle {steps}               answers after that many further server steps: {step}
//   health {entity}              {health, max, dead}
//   chest {entity}               what a chest (or any inventory) holds: {slots}
//   save                         has the world written now: {revision}, once the file is there
// The bots' ops (arm, swing, block) are in FightOps.cs, the bots that join by themselves in AgentBots.cs.
// Another lab mod notes its own events with Mods.Send("lab-agent", "event", """{"event": "done", "count": 3}"""): it
// becomes the event `<its id>.done`.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;

namespace LabBotTest;

public sealed partial class LabBotTestMod
{
    private const double LongestWait = 40;  // kiln.net forgets a lab peer that is silent for 60 s
    private const int MostEvents = 500;     // in one answer: a message carries 256 KiB

    private EventLog _events = null!;
    private FileStream _file = null!;
    private readonly List<(NetPeer Peer, long Seq, EventWait Wait)> _waits = [];
    private readonly Dictionary<string, int> _faults = [];
    private double _clock;  // the game's clock in seconds since the mod loaded
    private bool _open, _running;

    partial void MoreOnLoad()
    {
        // a lab without its events proves nothing: when the file cannot be written the mod fails to load, and says why
        Directory.CreateDirectory(Context.DataDirectory);  // Kiln names the folder, a mod makes it
        var path = Path.Combine(Context.DataDirectory, "events.jsonl");
        var before = File.Exists(path) ? File.ReadLines(path).LongCount() : 0;
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _events = new EventLog(line =>
        {
            _file.Write(System.Text.Encoding.UTF8.GetBytes(line));
            _file.Flush();
        }, () => DateTime.UtcNow, before);
        _bits = LoadBits();
        _hit = LoadHits();
        _choice = LoadChoice();
        _ranged = LoadRanged();
        Events.On<ModsLoadedEvent>(e => Raise("mods.done", new()
        {
            ["loaded"] = e.Loaded.Count,
            ["failed"] = e.NotLoaded.Count(m => m.State == ModState.Failed),
            ["skipped"] = e.NotLoaded.Count(m => m.State != ModState.Failed),
            ["failed_mods"] = new JsonArray(e.NotLoaded.Where(m => m.State == ModState.Failed).Select(m => (JsonNode)$"{m.Id}: {m.Error}").ToArray()),
        }));
        Registries.Ready += ready =>
        {
            if (ready.World is not null) Raise("registry.done", new() { ["generation"] = ready.Generation });
        };
        Events.On<WorldSavedEvent>(e =>
        {
            if (e.Success) Raise("world.saved", new() { ["revision"] = e.Revision });
            else Fault("the game", $"the world was not written: {e}");
        });
        Context.Messages.On("event", m => Told(m.Sender, m.Payload));
        Context.Tick.Pre += AgentPre;
        Context.Tick.Post += AgentPost;
        Log.Info($"lab-agent: events go to {_file.Name}");
    }

    public override void OnUnload()
    {
        try { WatchFaults(); }  // those of the last half second
        finally { _file.Dispose(); }
    }

    private void Raise(string name, JsonObject? fields = null) => _events.Add(name, fields);

    private void Fault(string mod, string text)
    {
        Raise("fault", new() { ["mod"] = mod, ["text"] = text });
        Log.Error($"lab-agent: fault of {mod}: {text}");
    }

    private void Told(string mod, object? payload)
    {
        try
        {
            var told = JsonNode.Parse(payload as string ?? throw new ArgumentException("the message is no JSON text")) as JsonObject
                       ?? throw new ArgumentException("the message is no JSON object");
            var name = (string?)told["event"] ?? throw new ArgumentException("the message has no \"event\"");
            told.Remove("event");
            Raise($"{mod}.{name}", told);
        }
        catch (Exception e) when (e is ArgumentException or JsonException or InvalidOperationException)
        {
            Fault(mod, $"its event for the lab agent is refused: {e.Message}");
        }
    }

    private void AgentPre(in TickInfo tick)
    {
        _events.Step = tick.Step;
        var seconds = tick.ClockDelta / 60.0;
        _clock += seconds;
        if (!_open)
        {
            _open = true;  // requests are answered from steps, so from now on
            Raise("channel.open", new() { ["channel"] = "labbot:control", ["version"] = "1" });
        }
        if (!_running && Lifecycle.IsServerRunning)
        {
            _running = true;
            Raise("world.running");
        }
        PressButtons(seconds);
    }

    private void AgentPost(in TickInfo tick)
    {
        _events.Step = tick.Step;
        try
        {
            if (tick.Step % 30 == 0) WatchFaults();
            CountHits();
            WatchBots();
        }
        finally { AnswerWaits(tick.WallDeltaMs / 1000); }  // whatever went wrong above: a script gets its answer
    }

    // Kiln counts a mod's exceptions; what Kiln itself logs as a fault is in kiln.log alone
    private void WatchFaults()
    {
        foreach (var mod in Mods.All)
        {
            var stats = mod.Stats;
            var known = _faults.GetValueOrDefault(mod.Id);
            if (stats.Faults < known) known = 0;  // loaded again: Kiln counts anew
            if (stats.Faults > known) Fault(mod.Id, $"{stats.LastFaultMessage} ({stats.Faults - known} new)");
            _faults[mod.Id] = stats.Faults;
        }
    }

    private void AnswerWaits(double seconds)
    {
        for (var i = _waits.Count - 1; i >= 0; i--)
        {
            var (peer, seq, wait) = _waits[i];
            if (wait.Look(_events, seconds) is not { } answer) continue;
            _waits.RemoveAt(i);
            answer["seq"] = seq;
            try { Send(peer, answer); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { Log.Info($"lab-agent: the answer to a wait did not go out (is its script gone?): {e.Message}"); }
        }
    }

    partial void MoreOps(string op, JsonObject rq, NetPeer sender, long seq, ref JsonObject? answer) => answer = op switch
    {
        "events" => EventsSince(rq),
        "wait" => Wait(rq, sender, seq),
        "mark" => Mark(rq),
        "clock" => Clock(),
        "settle" => Settle(rq, sender, seq),
        "health" => HealthOf(rq),
        "chest" => new JsonObject { ["entity"] = U32(rq, "entity"), ["slots"] = SlotsOf(new EntityId(U32(rq, "entity"))) },
        "save" => Save(sender, seq),
        "arm" => Arm(rq, sender, seq),
        "swing" => Swing(rq),
        "block" => Block(rq, sender, seq),
        _ => null,
    };

    private JsonObject Clock() =>
        new() { ["step"] = _events.Step, ["utc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["last"] = _events.Last };

    private JsonObject Mark(JsonObject rq)
    {
        var name = (string?)rq["name"] ?? throw new ArgumentException("no name");
        Raise("mark", new() { ["name"] = name });
        return Clock();
    }

    private JsonObject EventsSince(JsonObject rq)
    {
        var name = (string?)rq["name"];
        var since = Since(rq);
        if (_events.Forgotten(since) is { } gone)
            throw new ArgumentException($"events: those up to number {gone} are only in events.jsonl, ask for the ones since {gone} or later");
        var list = new JsonArray();
        foreach (var (n, e) in _events.After(since))
        {
            since = n;
            if (name is not null && !EventLog.Is(e, name, null)) continue;
            var copy = (JsonObject)e.DeepClone();
            copy["n"] = n;
            list.Add(copy);
            if (list.Count == MostEvents) break;
        }
        return new JsonObject { ["events"] = list, ["last"] = since };
    }

    private long Since(JsonObject rq) => _events.Known(rq["since"]?.GetValue<long>() ?? 0);

    private JsonObject Wait(JsonObject rq, NetPeer sender, long seq)
    {
        string[] names = rq["event"] switch
        {
            JsonArray several => several.Select(n => (string)n!).ToArray(),
            { } one => [(string)one!],
            null => throw new ArgumentException("wait: no event"),
        };
        var count = rq["count"]?.GetValue<int>() ?? 1;
        var within = rq["within"]?.GetValue<double>() ?? 10;
        if (count is < 1 or > MostEvents) throw new ArgumentException($"wait: count {count} is not 1 to {MostEvents}");
        if (within is not (>= 0 and <= LongestWait)) throw new ArgumentException($"wait: within {within} is not 0 to {LongestWait} seconds (ask again for longer)");
        var wait = new EventWait(names, rq["where"] as JsonObject, count, Since(rq), within);
        if (wait.Look(_events, 0) is { } now) return now;
        _waits.Add((sender, seq, wait));
        return new JsonObject { ["pending"] = true };
    }

    private JsonObject Settle(JsonObject rq, NetPeer sender, long seq)
    {
        var steps = rq["steps"]?.GetValue<int>() ?? throw new ArgumentException("settle: no steps");
        if (steps is < 1 or > 3600) throw new ArgumentException($"settle: {steps} is not 1 to 3600 steps");
        var until = _events.Step + (ulong)steps;
        Later(sender, seq, async () =>
        {
            while (_events.Step < until) await Context.Scheduler.NextTick();
            return Clock();
        });
        return new JsonObject { ["pending"] = true };
    }

    private static JsonObject HealthOf(JsonObject rq)
    {
        var entity = new EntityId(U32(rq, "entity"));
        if (!Combat.TryGetHealth(entity, out var h))
            return Error($"entity {entity} has no health ({(World.Exists(entity) ? "it is no creature or player" : "it is gone")})");
        return new JsonObject { ["entity"] = entity.Value, ["health"] = h.Current, ["max"] = h.Max, ["dead"] = h.Dead };
    }

    private JsonObject Save(NetPeer sender, long seq)
    {
        Later(sender, seq, async () =>
        {
            var r = await Saves.Request();
            return r.Success ? new JsonObject { ["revision"] = r.Revision } : Error($"the world was not saved: {r.Error}");
        });
        return new JsonObject { ["pending"] = true };
    }
}
