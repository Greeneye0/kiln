// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln;

namespace RejoinTest;

public sealed class RejoinTestMod : Mod
{
    private const string BotName = "Rejoin Test";
    private readonly HashSet<int> observedSpawns = [];
    private readonly HashSet<int> observedHealth = [];
    private IDisposable? falls;

    public override void OnLoad()
    {
        if (!Capabilities.Is("labbot.join")) return;
        Context.Tick.Pre += Observe;
        falls = Events.On<EntityFallEvent>(fall =>
        {
            if (LabBots.All().Any(bot => bot.Name == BotName && bot.InGame && bot.Entity == fall.Entity))
                Record("fall-event", new
                {
                    fall.Step, fall.Entity.Value, fall.Position, fall.Distance, fall.OriginalDamage, fall.HealthBefore, fall.Canceled,
                });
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
            if (!bot.InGame || bot.Name != BotName || observedHealth.Contains(bot.Id)) continue;
            if (!World.TryGetPosition(bot.Entity, out var position)) continue;
            var player = new { bot.Id, bot.Entity.Value, bot.Connection, bot.Machine, bot.InGameStep, bot.CharacterId };
            if (observedSpawns.Add(bot.Id)) Record("first-position", new { tick.Step, player, position });
            var health = Combat.GetHealth(bot.Entity);
            if (health is { HasActor: true, Dead: false, Invulnerable: false, Current: > 0 })
            {
                observedHealth.Add(bot.Id);
                Record("first-health-without-kiln-god", new { tick.Step, player, position, health });
            }
        }
    }

    private void Record(string kind, object observation) =>
        Log.Info($"rejoin-test {kind} {JsonSerializer.Serialize(observation)}");
}
