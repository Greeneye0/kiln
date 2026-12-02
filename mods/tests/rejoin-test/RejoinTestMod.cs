// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln;

namespace RejoinTest;

public sealed class RejoinTestMod : Mod
{
    private const string BotName = "Rejoin Test";
    private readonly HashSet<int> observedSpawns = [];
    private readonly HashSet<int> observedMortality = [];
    private IDisposable? falls;

    public override void OnLoad()
    {
        if (!Capabilities.Is("labbot.join")) return;
        Context.Tick.Pre += Observe;
        falls = Events.On<EntityFallEvent>(fall =>
        {
            if (LabBots.All().Any(bot => bot.Name == BotName && bot.InGame && bot.Entity == fall.Entity))
                Record("fall", new { fall.Step, fall.Entity.Value, fall.Position, fall.Distance, fall.OriginalDamage, fall.HealthBefore });
        }, receiveCanceled: true);
    }

    public override void OnUnload()
    {
        Context.Tick.Pre -= Observe;
        falls?.Dispose();
    }

    private void Observe(in TickInfo tick)
    {
        foreach (var bot in LabBots.All())
        {
            if (!bot.InGame || bot.Name != BotName || observedMortality.Contains(bot.Id)) continue;
            if (!World.TryGetPosition(bot.Entity, out var position)) continue;
            var health = Combat.GetHealth(bot.Entity);
            var observation = new { tick.Step, bot.Id, bot.Connection, bot.InGameStep, bot.CharacterId, position, health };
            if (observedSpawns.Add(bot.Id)) Record("first-position", observation);
            if (health is { Dead: false, Invulnerable: false, Current: > 0 })
            {
                observedMortality.Add(bot.Id);
                Record("first-mortal-health", observation);
            }
        }
    }

    private void Record(string kind, object observation) =>
        Log.Info($"rejoin-test {kind} {JsonSerializer.Serialize(observation)}");
}
