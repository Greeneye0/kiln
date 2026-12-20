// SPDX-License-Identifier: MIT
// Lab only (0.2.0-dev.33.23). Once a lab bot is in the world (drive.py sends one), this mod prints
// "maxhealth-share-test: PASS|FAIL|INFO ..." and "maxhealth-share-test: done". The bot is the caster of every hit.
// For an ordinary enemy (a Vukah), an elite and a boss, each:
//  - its poison resistance, measured: one tick of a status block's fixed 100 poison (the block's own typed hit), so
//    s = health lost / 100;
//  - Combat.Damage(target, 100, DamageType.Poison, bot), the typed C# hit: it loses what the block's 100 poison took (the
//    same resistance), and Combat.Damage(target, 100) (true damage, no kind) 100;
//  - a status whose onTick deals { poison: 6, maxHealthShare: { poison: 0.1 }, elite: { maxHealthCap: 20 },
//    boss: { maxHealthCap: 15 } }: each tick loses (6 + 10% of its maximum health then, at most 20 on an elite and 15 on a
//    boss) x s.
// Then the ordinary enemy's maximum health is raised (a status that modifies max-health) and the share ticks again: each
// tick takes 10% of the new maximum.
using System.Diagnostics;
using Kiln;

namespace MaxHealthShareTest;

public sealed class MaxHealthShareTestMod : Mod
{
    private const float Share = 0.1f, EliteCap = 20, BossCap = 15, Fixed = 6;
    private int _pass, _fail;
    private readonly List<EntityDamagedEvent> _damaged = [];
    private readonly List<EntityId> _spawned = [];
    private BlockHandle<StatusBlock>? _gas, _probe, _bulk;

    public override void OnLoad()
    {
        _gas = Blocks.Define("gas", new StatusBlock
        {
            Name = "Lab Gas", Kind = StatusKind.Debuff, Seconds = 3.5, TickEvery = 1,
            OnTick = [new EffectBlock
            {
                Damage = new DamageBlock
                {
                    Poison = Fixed, Flat = true,
                    MaxHealthShare = new DamageShares { Poison = Share },
                    Elite = new MaxHealthPart { MaxHealthCap = EliteCap },
                    Boss = new MaxHealthPart { MaxHealthCap = BossCap },
                },
                Flinch = Flinch.None,
            }],
        });
        _probe = Blocks.Define("probe", new StatusBlock
        {
            Name = "Lab Poison Probe", Kind = StatusKind.Debuff, Seconds = 1.5, TickEvery = 1,
            OnTick = [new EffectBlock { Damage = new DamageBlock { Poison = 100, Flat = true }, Flinch = Flinch.None }],
        });
        _bulk = Blocks.Define("bulk", new StatusBlock
        {
            Name = "Lab Bulk", Kind = StatusKind.Buff, Seconds = 120,
            Modifies = new Dictionary<Stat, double> { [Stat.MaxHealth] = 2000 },
        });
        Events.On<EntityDamagedEvent>(e =>
        {
            lock (_damaged) _damaged.Add(e);
        }, EventPriority.Monitor);
        _ = Run();
    }

    private void Info(string s) => Log.Info("maxhealth-share-test: INFO " + s);
    private bool Check(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"maxhealth-share-test: {(ok ? "PASS" : "FAIL")} {what}");
        return ok;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private int Mark() { lock (_damaged) return _damaged.Count; }

    private List<EntityDamagedEvent> On(EntityId target, int since)
    {
        lock (_damaged) return _damaged.Skip(since).Where(e => (e.Target == target || e.RootTarget == target) && e.Amount > 0).ToList();
    }

    private static string Show(IEnumerable<EntityDamagedEvent> es) =>
        string.Join(", ", es.Select(e => $"{e.Amount} (max {e.HealthMax}, by {e.Attacker}, attacks {e.Attacks}, program {e.ProgramId:x8}, kinds {e.DamageByType})"));

    private async Task<EntityId> Make(string template, WorldPosition at)
    {
        var e = await Spawn.Entity(template, at, 0, new SpawnOptions { Tag = "maxhealth-share-test", Flags = SpawnFlags.Transient });
        _spawned.Add(e);
        return e;
    }

    private void Gone(EntityId e)
    {
        try { if (Spawn.Exists(e)) Spawn.Destroy(e); } catch { }
    }

    private static void Full(EntityId e)
    {
        if (Combat.GetHealth(e) is { Max: > 0 } h) Combat.SetHealth(e, h.Max);
    }

    private async Task Run()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            while (!Spawn.WorldRunning && sw.Elapsed.TotalSeconds < 300) await Steps(1);
            EntityId bot = EntityId.None;
            WorldPosition at = default;
            while (sw.Elapsed.TotalSeconds < 900)
            {
                var p = Players.All.FirstOrDefault();
                if (p is not null && World.Position(p.Entity) is { } pos)
                {
                    bot = p.Entity;
                    at = pos;
                    break;
                }
                await Steps(15);
            }
            if (bot.IsNone) { Check(false, "a lab bot joined (no player came within 15 minutes)"); return; }
            Info($"bot {bot} at {at}; gas {_gas?.Guid} probe {_probe?.Guid} bulk {_bulk?.Guid}");
            Info($"capabilities: abilities natives sync {Capabilities.Get("abilities.natives.sync")}; abilities.programs {Capabilities.Get("abilities.programs")}");
            await Steps(120);

            var grunt = await Make("Enemy_Vukah_Melee", new WorldPosition(at.X + 6, at.Y + 0.5, at.Z));
            await Steps(30);
            var s = await Ordinary(bot, grunt);
            if (s is { } sv) await Raised(bot, grunt, sv);
            Gone(grunt);

            var elite = await First(Elites(), new WorldPosition(at.X - 6, at.Y + 0.5, at.Z));
            if (Check(!elite.IsNone, $"an elite spawned ({Name(elite)})")) await Ranked(bot, elite, "elite", EliteCap);
            Gone(elite);

            var boss = await First(Bosses(), new WorldPosition(at.X, at.Y + 0.5, at.Z + 10));
            if (Check(!boss.IsNone, $"a boss spawned ({Name(boss)})")) await Ranked(bot, boss, "boss", BossCap);
            Gone(boss);
        }
        catch (Exception e)
        {
            Check(false, $"threw: {e}");
        }
        finally
        {
            foreach (var e in _spawned) Gone(e);
            Info($"summary: {_pass} PASS, {_fail} FAIL");
            Log.Info("maxhealth-share-test: done");
        }
    }

    private readonly Dictionary<EntityId, string> _names = [];
    private string Name(EntityId e) => _names.TryGetValue(e, out var n) ? n : "none";

    private static IEnumerable<string> Elites() =>
        new[] { "Enemy_Skeleton_Elite_Melee01_Dungeon", "Enemy_Scavenger_Melee_Elite", "Enemy_Skeleton_Melee_Elite", "Enemy_Vukah_Melee_Elite_Armored" }
            .Where(n => Creatures.Template(n) is { IsElite: true, IsBoss: false });

    private static IEnumerable<string> Bosses() =>
        Creatures.Templates.Where(t => t.IsBoss && t.Kind == CreatureKind.Enemy && !t.Name.Contains("Phase2", StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Name.Contains("Dragon", StringComparison.OrdinalIgnoreCase)).ThenBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => t.Name).Take(8);

    private async Task<EntityId> First(IEnumerable<string> names, WorldPosition at)
    {
        foreach (var name in names)
        {
            try
            {
                var e = await Make(name, at);
                await Steps(30);
                if (Combat.GetHealth(e) is { Max: > 0, Dead: false, Invulnerable: false } h)
                {
                    _names[e] = name;
                    Info($"{name}: {e}, health {h}");
                    return e;
                }
                Info($"{name}: {e} has health {Combat.GetHealth(e)}; next");
                Gone(e);
            }
            catch (Exception ex) { Info($"{name}: {ex.Message}"); }
        }
        return EntityId.None;
    }

    // The target's poison resistance as the share: health lost to one 100-poison tick of a block / 100. Also checks the typed
    // Combat.Damage against it.
    private async Task<double?> Resistance(EntityId bot, EntityId target, string who)
    {
        Full(target);
        var since = Mark();
        await Abilities.ApplyBuff(target, _probe!.Guid, source: bot);
        await Steps(150);
        var probe = On(target, since);
        Info($"{who}: the probe's ticks: {Show(probe)}");
        if (!Check(probe.Count > 0, $"{who}: a block's 100 poison hit it ({probe.Count} tick(s))")) return null;
        var lost = probe[0].Amount;
        var s = lost / 100.0;
        Info($"{who}: 100 poison from a block took {lost}: poison counts {s:0.###}x on it");

        Full(target);
        since = Mark();
        var typed = await Combat.Damage(target, 100, DamageType.Poison, bot);
        await Steps(10);
        Info($"{who}: Combat.Damage(100, Poison): {typed}; events {Show(On(target, since))}");
        Check(typed.Applied && Math.Abs(typed.HealthBefore - typed.HealthAfter - lost) <= 1,
            $"{who}: Combat.Damage(target, 100, DamageType.Poison, bot) took what the block's 100 poison took ({typed.HealthBefore - typed.HealthAfter} vs {lost}): the same resistance");

        Full(target);
        since = Mark();
        var fire = await Combat.Damage(target, 100, DamageType.Fire, bot);
        await Steps(10);
        Info($"{who}: Combat.Damage(100, Fire): {fire} (its own fire resistance)");

        Full(target);
        var plain = await Combat.Damage(target, 100, bot);
        await Steps(10);
        Info($"{who}: Combat.Damage(100) without a kind (true damage): {plain}");
        Full(target);
        return s;
    }

    // Each tick of the gas: (6 + 10% of the maximum then, capped) x s.
    private async Task<List<EntityDamagedEvent>> Gas(EntityId bot, EntityId target, string who, double s, float? cap)
    {
        Full(target);
        var since = Mark();
        await Abilities.ApplyBuff(target, _gas!.Guid, source: bot);
        await Steps(300);
        var ticks = On(target, since);
        Info($"{who}: the gas's ticks: {Show(ticks)}");
        Check(ticks.Count >= 2, $"{who}: the gas ticked ({ticks.Count} tick(s))");
        foreach (var t in ticks)
        {
            var share = Share * t.HealthMax;
            var raw = Fixed + (cap is { } c ? Math.Min(c, share) : share);
            var want = raw * s;
            Check(Math.Abs(t.Amount - want) <= 1.5 + want * 0.02,
                $"{who}: a tick took {t.Amount} = (6 + {(cap is { } cc && share > cc ? $"the cap {cc}" : $"10% of {t.HealthMax}")}) x {s:0.###} = {want:0.#}");
        }
        Full(target);
        return ticks;
    }

    private async Task<double?> Ordinary(EntityId bot, EntityId grunt)
    {
        Info($"ordinary: {grunt}, health {Combat.GetHealth(grunt)}");
        var s = await Resistance(bot, grunt, "ordinary");
        if (s is not { } sv || sv <= 0) return null;
        await Gas(bot, grunt, "ordinary", sv, null);
        return sv;
    }

    private async Task Raised(EntityId bot, EntityId grunt, double s)
    {
        var before = Combat.GetHealth(grunt)?.Max ?? 0;
        await Abilities.ApplyBuff(grunt, _bulk!.Guid, source: bot);
        await Steps(30);
        var after = Combat.GetHealth(grunt)?.Max ?? 0;
        Info($"raised: maximum health {before} -> {after}");
        if (after <= before) { Info("raised: the max-health status did not raise this creature's maximum; the changed-maximum case is not shown"); return; }
        var ticks = await Gas(bot, grunt, "raised", s, null);
        Check(ticks.Count > 0 && ticks.All(t => t.HealthMax == after), $"raised: every tick saw the new maximum ({string.Join(", ", ticks.Select(t => t.HealthMax))})");
        await Abilities.RemoveBuff(grunt, BuffId.Of(_bulk.Guid));
    }

    private async Task Ranked(EntityId bot, EntityId target, string who, float cap)
    {
        var s = await Resistance(bot, target, who);
        if (s is not { } sv || sv <= 0) { Info($"{who}: no resistance measured, no gas"); return; }
        var max = Combat.GetHealth(target)?.Max ?? 0;
        if (Share * max <= cap) Info($"{who}: 10% of its {max} is under the cap {cap}: the cap is not reached");
        var ticks = await Gas(bot, target, who, sv, cap);
        if (Share * max > cap)
            Check(ticks.Count > 0 && ticks.All(t => t.Amount < (Fixed + Share * t.HealthMax) * sv - 2),
                $"{who}: every tick is under the uncapped {(Fixed + Share * max) * sv:0.#}: the {who} cap {cap} held");
    }
}
