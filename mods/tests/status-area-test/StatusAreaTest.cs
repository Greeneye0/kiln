// SPDX-License-Identifier: MIT
using Kiln;

namespace StatusAreaTest;

// The delivery runs on the dedicated server. It must re-query around the holder after each wait.
public sealed class StatusAreaTestMod : Mod
{
    private readonly List<EntityId> _spawned = [];
    private readonly List<ImpactDamageEvent> _pulses = [];

    public override void OnLoad()
    {
        if (!Client.IsDedicatedServer) return;
        Events.On<ImpactNativeEvent>(e =>
        {
            if (e is ImpactDamageEvent h && Math.Abs(h.Damage.Fog - 15) < 0.001)
            {
                _pulses.Add(h);
                Log.Info($"status-area-test: pulse {h.Attacker} -> {h.Target} shroud {h.Damage.Fog} step {h.Step}");
            }
        });
        _ = Run();
    }

    private async Task Ticks(int n)
    {
        for (int i = 0; i < n; ++i) await Context.Scheduler.NextTick();
    }

    private async Task<EntityId> Make(WorldPosition at, bool ally)
    {
        var id = await Spawn.Entity("Enemy_Scavenger_Melee03", at, 0,
            new SpawnOptions { Tag = "status-area-test", Flags = SpawnFlags.Transient });
        _spawned.Add(id);
        await Ticks(5);
        var creature = Creatures.Of(id);
        creature.AiEnabled = false;
        if (ally) creature.Faction = Faction.PlayerAlly;
        return id;
    }

    private static void Require(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    private async Task Run()
    {
        try
        {
            while (!Spawn.WorldRunning) await Ticks(1);
            await Ticks(70);
            var area = Blocks.Find("pulse") ?? throw new InvalidOperationException("No pulse status");
            var slow = Blocks.Find("pulse-slow") ?? throw new InvalidOperationException("No slow status");
            var at = new WorldPosition(3865.8, 833, 1433.8);
            var next = at with { X = at.X + 14 };
            var holder = await Make(at, true);
            var friend = await Make(at with { Z = at.Z + 2 }, true);
            var first = await Make(at with { X = at.X + 2 }, false);
            var second = await Make(next with { X = next.X + 2 }, false);
            await Ticks(5);
            bool Slowed(EntityId id) => Abilities.BuffsOf(id).Any(b => b.Id == slow.Id);
            int Hp(EntityId id) => Combat.GetHealth(id)?.Current ?? throw new InvalidOperationException($"No health for {id}");
            async Task Pair(EntityId target)
            {
                int hp = Hp(target);
                int count = _pulses.Count;
                for (int i = 0; i < 150 && _pulses.Count < count + 2; i++) await Ticks(1);
                await Ticks(4);
                Log.Info($"status-area-test: {holder} -> {target} health {hp} -> {Hp(target)}, slow {Slowed(target)}");
                Require(_pulses.Skip(count).Select(h => h.Step).Distinct().Count() >= 2, $"Missing pulses on separate steps for {target}");
                Require(_pulses.Skip(count).All(h => h.Attacker == holder && h.Target == target), "Wrong caster or target");
                Require(Hp(target) < hp && Slowed(target), $"Missing damage or slow on {target}");
            }
            await Abilities.ApplyBuff(holder, area.Guid, null, holder);
            await Pair(first);
            Require(!Slowed(second) && !Slowed(friend) && !Slowed(holder), "Slow on distant enemy or ally");
            var move = await Teleport.To(holder, next);
            Require(move.Moved, $"Holder move failed: {move.Status}");
            await Pair(second);
            var removed = await Abilities.RemoveBuff(holder, area.Guid);
            Require(removed.Ok, $"Aura removal failed: {removed.Reason}");
            await Ticks(5);
            Require(!Abilities.BuffsOf(holder).Any(b => b.Id == area.Id), "Aura remained on the holder");
            int end = _pulses.Count;
            await Ticks(75);
            Require(end == _pulses.Count && !Slowed(first) && !Slowed(second), "Effect remained after removal");
            Log.Info("status-area-test: PASS moved, repeated pulses, enemy filtering, attribution, damage, slow and removal");
        }
        catch (Exception e) { Log.Error($"status-area-test: FAIL {e}"); }
        finally { foreach (var e in _spawned) Spawn.Destroy(e); }
    }
}
