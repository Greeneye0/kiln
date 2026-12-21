// SPDX-License-Identifier: MIT
// Lab only (0.2.0-dev.33.23). Once a lab bot is in the world (drive.py sends one), this mod prints
// "maxhealth-share-test: PASS|FAIL|INFO ..." and "maxhealth-share-test: done". The bot is the caster of every hit.
// For an ordinary enemy (a Vukah), an elite and a boss, each:
//  - how poison hurts it, measured: one tick each of two status blocks' fixed 20 and 60 poison (the block's own typed hit), so
//    health lost = a x poison - b (a: its poison resistance, b: what it takes off any hit; both small enough not to kill);
//  - Combat.DamageOfKind(target, 20 / 60, DamageType.Poison, bot), the typed C# hit: it loses what the block's 20 / 60 poison took
//    (the same resistance); Combat.DamageOfKind(target, 60, DamageType.Fire, bot) and Combat.Damage(target, 60) (true damage) for
//    comparison; the game's Health_Max attribute next to its health's maximum;
//  - a status whose onTick deals { poison: 6, maxHealthShare: { poison: 0.1 }, elite: { maxHealthCap: 20 },
//    boss: { maxHealthCap: 15 } }: each tick loses a x (6 + 10% of its maximum health then, at most 20 on an elite and 15 on
//    a boss) - b.
// Then the ordinary enemy's maximum health is raised (a status that modifies max-health) and the share ticks again: each
// tick takes 10% of the new maximum. An elite that takes no poison (a skeleton) is skipped for the next one.
// The reads: CreatureRanks.Of(target) is Ordinary / Elite / Boss, and each tick also matches what
// DamageBlock.MaxHealthShareFor(its maximum, that rank) says the share adds; MaxHealthShareFor(target) says the same.
// The witness (review 33.23): Combat.OnDamageCalculated records each gas hit's damage setup (Raw.Poison = 6 + the share the
// native added) and the target's poison multiplier then (Susceptible / PreTarget). The share each hit carried must equal
// MaxHealthShareFor(the maximum, the rank): that settles lab 1's boss ticks (11 where a x (6 + 15) - b said 16.8), a wrong
// maximum read (a share under 15) against a multiplier that changed in the fight (the share 15, the multiplier lower). When the
// multiplier at a tick is not the one the probes measured, the tick's amount check is INFO (the model does not apply then).
using System.Diagnostics;
using Kiln;

namespace MaxHealthShareTest;

public sealed class MaxHealthShareTestMod : Mod
{
    private const float Share = 0.1f, EliteCap = 20, BossCap = 15, Fixed = 6;
    private const int Low = 20, High = 60;
    private const uint HealthMaxAttribute = 0xDC8358BE;   // the game's Health_Max, the attribute the program reads
    private int _pass, _fail;
    private readonly List<EntityDamagedEvent> _damaged = [];
    private readonly List<EntityId> _spawned = [];
    private BlockHandle<StatusBlock>? _gas, _probeLow, _probeHigh, _bulk;
    // what the game's damage calculation saw of each poison hit while a gas runs (any thread: the handler runs on a worker)
    private readonly record struct Witness(EntityId Target, uint Program, bool HasRaw, float Raw, float PreTarget, float Susceptible,
        float Final, int Amount)
    {
        /// <summary>The target's own poison multiplier (its susceptibility) at this hit.</summary>
        public float Multiplier => PreTarget > 0 ? Susceptible / PreTarget : float.NaN;
        /// <summary>What the hit dealt per point of its setup's poison, all told (the caster's scaling and the target's multiplier).</summary>
        public float Factor => Raw > 0 ? Final / Raw : float.NaN;
    }
    private readonly List<Witness> _calc = [];
    private volatile bool _watching;
    private bool _witness;
    private readonly Dictionary<EntityId, float> _probeFactor = [];   // Final / Raw of the probes' hits, per target
    private static readonly DamageBlock GasDamage = new()
    {
        Poison = Fixed, Flat = true,
        MaxHealthShare = new DamageShares { Poison = Share },
        Elite = new MaxHealthPart { MaxHealthCap = EliteCap },
        Boss = new MaxHealthPart { MaxHealthCap = BossCap },
    };

    public override void OnLoad()
    {
        _gas = Blocks.Define("gas", new StatusBlock
        {
            Name = "Lab Gas", Kind = StatusKind.Debuff, Seconds = 3.5, TickEvery = 1,
            OnTick = [new EffectBlock
            {
                Damage = GasDamage,
                Flinch = Flinch.None,
            }],
        });
        _probeLow = Blocks.Define("probe-low", new StatusBlock
        {
            Name = "Lab Poison Probe 20", Kind = StatusKind.Debuff, Seconds = 1.5, TickEvery = 1,
            OnTick = [new EffectBlock { Damage = new DamageBlock { Poison = Low, Flat = true }, Flinch = Flinch.None }],
        });
        _probeHigh = Blocks.Define("probe-high", new StatusBlock
        {
            Name = "Lab Poison Probe 60", Kind = StatusKind.Debuff, Seconds = 1.5, TickEvery = 1,
            OnTick = [new EffectBlock { Damage = new DamageBlock { Poison = High, Flat = true }, Flinch = Flinch.None }],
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
            Info($"bot {bot} at {at}; gas {_gas?.Guid} probes {_probeLow?.Guid} {_probeHigh?.Guid} bulk {_bulk?.Guid}");
            Info($"capabilities: abilities natives sync {Capabilities.Get("abilities.natives.sync")}; abilities.programs {Capabilities.Get("abilities.programs")}; combat.damage_calc {Capabilities.Get("combat.damage_calc")}");
            Watch();
            await Steps(120);

            var grunt = await Make("Enemy_Vukah_Melee", new WorldPosition(at.X + 6, at.Y + 0.5, at.Z));
            _names[grunt] = "Enemy_Vukah_Melee";
            await Steps(30);
            if (await Model(bot, grunt, "ordinary") is { } m)
            {
                await Gas(bot, grunt, "ordinary", m, null);
                await Raised(bot, grunt, m);
            }
            Gone(grunt);

            var elite = EntityId.None;
            (double A, double B)? em = null;
            foreach (var name in Elites())
            {
                var e = await First([name], new WorldPosition(at.X - 6, at.Y + 0.5, at.Z));
                if (e.IsNone) continue;
                em = await Model(bot, e, "elite");
                if (em is not null) { elite = e; break; }
                Gone(e);
            }
            if (Check(!elite.IsNone && em is not null, $"an elite that poison hurts spawned ({Name(elite)})"))
                await Capped(bot, elite, "elite", EliteCap, em!.Value);
            Gone(elite);

            var boss = await First(Bosses(), new WorldPosition(at.X, at.Y + 0.5, at.Z + 10));
            if (Check(!boss.IsNone, $"a boss spawned ({Name(boss)})") && await Model(bot, boss, "boss") is { } bm)
                await Capped(bot, boss, "boss", BossCap, bm);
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

    // the witness: each poison hit's setup and multipliers at the game's damage calculation, while a gas runs
    private void Watch()
    {
        if (!Capabilities.Is("combat.damage_calc"))
        {
            Info("combat.damage_calc is not available: no witness of the share each hit carried (the tick model only)");
            return;
        }
        try
        {
            Combat.OnDamageCalculated((ref DamageCalculation hit) =>
            {
                if (!_watching || hit.Raw.Poison <= 0) return;
                var w = new Witness(hit.Target, hit.ProgramId, hit.HasRaw, hit.Raw.Poison, hit.PreTarget.Poison, hit.Susceptible.Poison,
                    hit.Final.Poison, hit.GameAmount);
                lock (_calc) _calc.Add(w);
            }, priority: int.MinValue);
            _witness = true;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or NotSupportedException)
        {
            Info($"no damage-calculation witness: {e.Message}");
        }
    }

    private readonly Dictionary<EntityId, string> _names = [];
    private string Name(EntityId e) => _names.TryGetValue(e, out var n) ? n : "none";

    private static IEnumerable<string> Elites() =>
        new[] { "Enemy_Vukah_Melee_Elite_Armored", "Enemy_Scavenger_Melee_Elite", "Enemy_Scavenger_Melee_EliteArmored01",
                "Enemy_Wildbeast_Boar_Summon_Shaman_Elite_Beast", "Enemy_Skeleton_Elite_Melee01_Dungeon", "Enemy_Skeleton_Melee_Elite" }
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

    // One tick of a probe status: the health it took (0: none).
    private async Task<int> Probe(EntityId bot, EntityId target, BlockHandle<StatusBlock> probe, string who)
    {
        Full(target);
        var since = Mark();
        var calcSince = CalcMark();
        _watching = true;
        await Abilities.ApplyBuff(target, probe.Guid, source: bot);
        await Steps(150);
        _watching = false;
        var ticks = On(target, since);
        var seen = Seen(target, calcSince);
        if (seen.Count > 0) _probeFactor[target] = seen[0].Factor;
        Info($"{who}: {probe.Block.Name}: {Show(ticks)}{(_witness ? "; damage calculation: " + ShowCalc(seen) : "")}");
        return ticks.Count > 0 ? ticks[0].Amount : 0;
    }

    private async Task<int> Typed(EntityId bot, EntityId target, int amount, DamageType type, string who)
    {
        Full(target);
        var since = Mark();
        var r = await Combat.DamageOfKind(target, amount, type, bot);
        await Steps(10);
        Info($"{who}: Combat.DamageOfKind({amount}, {type}): {r}; events {Show(On(target, since))}");
        return r.Applied ? r.HealthBefore - r.HealthAfter : -1;
    }

    // How poison hurts the target: lost = a x poison - b from a block's 20 and 60 poison; checks the typed C# hit against them.
    private async Task<(double A, double B)?> Model(EntityId bot, EntityId target, string who)
    {
        var health = Combat.GetHealth(target);
        var attr = Attributes.Get(target, HealthMaxAttribute);
        var max = Combat.GetMaxHealth(target);
        Info($"{who} {Name(target)}: health {health}; Health_Max attribute {attr}; GetMaxHealth {max}");
        var low = await Probe(bot, target, _probeLow!, who);
        var high = await Probe(bot, target, _probeHigh!, who);
        if (low <= 0 && high <= 0) { Info($"{who}: a block's poison does not hurt {Name(target)} (immune)"); return null; }
        Check(high > 0 && low > 0, $"{who}: a block's {Low} and {High} poison hit it ({low}, {high})");
        var a = (high - low) / (double)(High - Low);
        var b = a * Low - low;
        Info($"{who}: poison hurts it {a:0.###}x, less {b:0.##} a hit ({Low} -> {low}, {High} -> {high})");
        var tl = await Typed(bot, target, Low, DamageType.Poison, who);
        var th = await Typed(bot, target, High, DamageType.Poison, who);
        Check(Math.Abs(tl - low) <= 1 && Math.Abs(th - high) <= 1,
            $"{who}: Combat.DamageOfKind(target, {Low} / {High}, DamageType.Poison, bot) took what the block's {Low} / {High} poison took ({tl} vs {low}, {th} vs {high}): the same resistance");
        var fire = await Typed(bot, target, High, DamageType.Fire, who);
        Full(target);
        var plain = await Combat.Damage(target, High, bot);
        await Steps(10);
        Info($"{who}: {High} fire took {fire}, {High} without a kind (true damage) {plain.HealthBefore - plain.HealthAfter}");
        Full(target);
        return (a, b);
    }

    // Each tick of the gas: a x (6 + 10% of the maximum then, capped) - b.
    private async Task<List<EntityDamagedEvent>> Gas(EntityId bot, EntityId target, string who, (double A, double B) m, float? cap)
    {
        Full(target);
        var attr = Attributes.Get(target, HealthMaxAttribute);
        var rank = CreatureRanks.Of(target);
        var maxNow = Combat.GetHealth(target)?.Max ?? 0;
        // the entity read (review 33.23): the share the next hit on this target adds, its maximum and rank now
        var byEntity = GasDamage.MaxHealthShareFor(target).Poison;
        Check(Math.Abs(byEntity - GasDamage.MaxHealthShareFor(maxNow, rank).Poison) < 0.01,
            $"{who}: MaxHealthShareFor(target) says {byEntity:0.##} poison = MaxHealthShareFor({maxNow}, {rank?.DisplayName() ?? "unknown"})");
        var since = Mark();
        var calcSince = CalcMark();
        _watching = true;
        await Abilities.ApplyBuff(target, _gas!.Guid, source: bot);
        await Steps(300);
        _watching = false;
        var ticks = On(target, since);
        var seen = Seen(target, calcSince);
        Info($"{who}: the gas's ticks: {Show(ticks)}; Health_Max attribute {attr}");
        Check(ticks.Count >= 2, $"{who}: the gas ticked ({ticks.Count} tick(s))");
        var wantRank = who switch { "elite" => CreatureRank.Elite, "boss" => CreatureRank.Boss, _ => CreatureRank.Ordinary };
        Check(rank == wantRank, $"{who}: CreatureRanks.Of(target) is {rank?.DisplayName() ?? "unknown"} (want {wantRank.DisplayName()})");
        // the witness: the share each hit carried (its setup's poison less the block's 6) against the read
        var shareWant = GasDamage.MaxHealthShareFor(maxNow, rank).Poison;
        if (_witness)
        {
            Info($"{who}: the game's damage calculation of the gas hits: {ShowCalc(seen)}");
            if (Check(seen.Count > 0 && seen.All(w => w.HasRaw), $"{who}: the damage calculation saw the gas hits with their setup ({seen.Count})"))
                foreach (var w in seen)
                    Check(Math.Abs(w.Raw - Fixed - shareWant) <= 0.05,
                        $"{who}: WITNESS the share the native added {w.Raw - Fixed:0.##} = MaxHealthShareFor({maxNow}, {rank?.DisplayName() ?? "unknown"}).Poison {shareWant:0.##}");
        }
        var probeFactor = _probeFactor.TryGetValue(target, out var pf) ? pf : float.NaN;
        for (var i = 0; i < ticks.Count; i++)
        {
            var t = ticks[i];
            var read = GasDamage.MaxHealthShareFor(t.HealthMax, rank).Poison;
            var byRead = m.A * (Fixed + read) - m.B;
            var share = Share * t.HealthMax;
            var raw = Fixed + (cap is { } c ? Math.Min(c, share) : share);
            var want = m.A * raw - m.B;
            var rawSeen = (t.Amount + m.B) / m.A;
            var model = $"{who}: a tick took {t.Amount} = {m.A:0.###} x (6 + {(cap is { } cc && share > cc ? $"the cap {cc}" : $"10% of {t.HealthMax}")}) - {m.B:0.##} = {want:0.#} (the hit it took: {rawSeen:0.#} poison); by MaxHealthShareFor({t.HealthMax}, {rank?.DisplayName() ?? "unknown"}) = {read:0.#}: {byRead:0.#}";
            // the model holds while the hit's factor (Final / Raw) is the probes'; in a fight the target's multiplier can change
            var factor = seen.Count == ticks.Count ? seen[i].Factor : float.NaN;
            if (float.IsNaN(factor) || float.IsNaN(probeFactor) || Math.Abs(factor - probeFactor) <= 0.05 * probeFactor)
                Check(Math.Abs(t.Amount - want) <= 1.5 && Math.Abs(t.Amount - byRead) <= 1.5, model);
            else
                Info($"{model}; not checked: this hit's factor was x{factor:0.###} (target multiplier x{seen[i].Multiplier:0.###}), the probes' x{probeFactor:0.###}: the witness checks the share");
        }
        Full(target);
        return ticks;
    }

    private int CalcMark() { lock (_calc) return _calc.Count; }

    private List<Witness> Seen(EntityId target, int since)
    {
        lock (_calc) return _calc.Skip(since).Where(w => w.Target == target).ToList();
    }

    private static string ShowCalc(IEnumerable<Witness> ws) => string.Join(", ", ws.Select(w =>
        $"setup {w.Raw:0.##} poison (beyond 6: {w.Raw - Fixed:0.##}), pre-target {w.PreTarget:0.##}, target multiplier x{w.Multiplier:0.###}, final {w.Final:0.##} (x{w.Factor:0.###} of the setup), amount {w.Amount}, program {w.Program:x8}"));

    private async Task Raised(EntityId bot, EntityId grunt, (double A, double B) m)
    {
        var before = Combat.GetHealth(grunt)?.Max ?? 0;
        await Abilities.ApplyBuff(grunt, _bulk!.Guid, source: bot);
        await Steps(30);
        var after = Combat.GetHealth(grunt)?.Max ?? 0;
        Info($"raised: maximum health {before} -> {after}; Health_Max attribute {Attributes.Get(grunt, HealthMaxAttribute)}");
        if (after <= before) { Info("raised: the max-health status did not raise this creature's maximum; the changed-maximum case is not shown"); return; }
        var ticks = await Gas(bot, grunt, "raised", m, null);
        Check(ticks.Count > 0 && ticks.All(t => t.HealthMax == after), $"raised: every tick saw the new maximum ({string.Join(", ", ticks.Select(t => t.HealthMax))})");
        await Abilities.RemoveBuff(grunt, BuffId.Of(_bulk.Guid));
    }

    private async Task Capped(EntityId bot, EntityId target, string who, float cap, (double A, double B) m)
    {
        var max = Combat.GetHealth(target)?.Max ?? 0;
        if (Share * max <= cap) Info($"{who}: 10% of its {max} is under the cap {cap}: the cap is not reached");
        var ticks = await Gas(bot, target, who, m, cap);
        if (Share * max > cap)
            Check(ticks.Count > 0 && ticks.All(t => t.Amount < m.A * (Fixed + Share * t.HealthMax) - m.B - 2),
                $"{who}: every tick is under the uncapped {m.A * (Fixed + Share * max) - m.B:0.#}: the {who} cap {cap} held");
    }
}
