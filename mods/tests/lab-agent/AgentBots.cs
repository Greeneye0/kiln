// SPDX-License-Identifier: MIT
// The agent's bots. The names in kiln/data/lab-agent/bots.json, [{"name": "Alder", "group": "admin"}], join as soon as
// the world runs, so a script finds them in the world and never waits for them one after the other. Every bot, also one
// a script joined, is said to be ready for gameplay the moment it is in the world: a new character's first scene (17.7 s)
// starts then, and `bot.intro_over` says when it ended.
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;

namespace LabBotTest;

public sealed partial class LabBotTestMod
{
    // the game marks the character ready a step or two after its client said so and starts the first scene then: a bot
    // that shows no scene for this long has none (a character that was in this world before)
    private const double NoSceneAfter = 2;

    private sealed class Watched(EntityId entity, double since)
    {
        public readonly EntityId Entity = entity;
        public double Since = since;
        public bool Scene, Free;
    }

    private readonly Dictionary<int, Watched> _watched = [];
    private readonly HashSet<int> _left = [];  // LabBots.All goes on naming a bot that is gone
    private bool _joined;

    private void WatchBots()
    {
        IReadOnlyList<LabBotInfo> bots;
        try
        {
            if (!_joined && _running && LabBots.Status().Available) JoinBots();
            bots = LabBots.All();
        }
        catch (KilnUnavailableException) { return; }  // no lab server: labbot-test's OnLoad logged it
        foreach (var b in bots)
        {
            if (b.Ended)  // also one that never got into the world: a script waits for it
            {
                if (!_left.Add(b.Id)) continue;
                _watched.Remove(b.Id);
                _fighters.Remove(b.Id);
                Raise("bot.left", new() { ["bot"] = b.Id, ["reason"] = b.Reason });
                continue;
            }
            if (b.InGame && !_watched.ContainsKey(b.Id))
            {
                _watched[b.Id] = new Watched(b.Entity, _clock);
                Raise("bot.spawned", new() { ["bot"] = b.Id, ["entity"] = b.Entity.Value, ["name"] = b.Name });
                try { LabBots.SetReady(b.Id); }
                catch (KilnUnavailableException e) { Fault("lab-agent", $"bot {b.Id} '{b.Name}' cannot be made ready to play: {e.Message}"); }
            }
            if (b.InGame && _watched.TryGetValue(b.Id, out var w) && !w.Free) WatchScene(b, w);
        }
    }

    private void WatchScene(LabBotInfo b, Watched w)
    {
        if (PlayerStates.Is(b.Entity, PlayerStateId.Spawning)) w.Scene = true;
        else if (PlayerStates.Is(b.Entity, PlayerStateId.IsReadyForGameplay) && (w.Scene || _clock - w.Since >= NoSceneAfter))
        {
            w.Free = true;
            Raise("bot.intro_over", new() { ["bot"] = b.Id, ["seconds"] = Math.Round(_clock - w.Since, 2), ["scene"] = w.Scene });
        }
    }

    private void JoinBots()
    {
        _joined = true;
        var path = Path.Combine(Context.DataDirectory, "bots.json");
        if (!File.Exists(path)) return;
        try
        {
            var list = JsonNode.Parse(File.ReadAllText(path)) as JsonArray ?? throw new JsonException("it is no JSON list");
            if (list.Count > LabBots.Max) throw new JsonException($"it names {list.Count} bots, a server takes {LabBots.Max}");
            foreach (var bot in list)
                Join(bot as JsonObject ?? throw new JsonException("""a bot is not written as {"name": "..."}"""));
        }
        catch (Exception e) when (e is JsonException or IOException or ArgumentException or InvalidOperationException)
        {
            Fault("lab-agent", $"the bots of {path} do not join: {e.Message}");
        }
    }

    private int? BotOf(uint entity)
    {
        foreach (var (id, w) in _watched)
            if (w.Entity.Value == entity) return id;
        return null;
    }
}
