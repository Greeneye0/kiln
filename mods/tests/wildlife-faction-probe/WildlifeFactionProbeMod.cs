// SPDX-License-Identifier: MIT
// Lab probe (b-gaby, 12-14): Creatures.Of(e).Faction for a Vukah, a Fae Deer and a Hophare spawned beside a combat villager
// (Base_NPC_Townfolk, staged as in villager-guard-test), and for whatever the villager takes as his target on Hold and on
// Attack: Faction (or what it throws), its per-entity component size and byte, its template's byte. Then a Neutral pair
// (Factions.RelatePair) on his target, Abilities.HarvestSequenceOf for T1/T7 tools, and PlaySequence of the harvest swings on
// him. Lines "faction-probe: ..."; ends "faction-probe: done". Result 12-14 (hz1): every Faction read Wildlife; the pair
// moved him off the deer in ~8 s and he did not go back in the 20 s watched; T7 tools have the T1 swings.
using System.Reflection;
using Kiln;

namespace WildlifeFactionProbe;

public sealed class WildlifeFactionProbeMod : Mod
{
    private const string Villager = "game:base_npc_townfolk";

    private void Info(string what) => Log.Info($"faction-probe: {what}");

    public override void OnBoot(BootContext boot)
    {
        // the lab readiness switch (kiln/data/kiln.creatures/force-ready; kiln.creatures reads it when it gets ready, after
        // OnBoot): this probe is a lab mod, never in a player's game
        try
        {
            var data = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Context.DataDirectory))!;
            var dir = Path.Combine(data, "kiln.creatures");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "force-ready"), "");
            Log.Info($"faction-probe: wrote {Path.Combine(dir, "force-ready")}");
        }
        catch (Exception x) { Log.Info($"faction-probe: force-ready not written: {x.Message}"); }

        var staged = BootDefinitions.For(boot).Define("lab", new VillagerCombatBlock { Villagers = [Villager] });
        if (!staged.Ok) throw new InvalidOperationException($"faction-probe: the block was not staged: {staged.Reason}");
    }

    public override void OnLoad()
    {
        if (Mods.Side != ModSide.Server) return;
        _ = Run();
    }

    private async Task Wait(double seconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds) await Context.Scheduler.NextTick();
    }

    private static readonly MethodInfo? ReadTemplate = typeof(World).GetMethod("TryReadTemplate", BindingFlags.Static | BindingFlags.NonPublic)
        ?.MakeGenericMethod(typeof(byte));

    private static string TemplateByte(EntityId e, string component)
    {
        if (ReadTemplate is null) return "no TryReadTemplate";
        var args = new object?[] { e, component, null };
        return (bool)ReadTemplate.Invoke(null, args)! ? args[2]!.ToString()! : "none";
    }

    private static string Pair(EntityId a, EntityId b)
    {
        if (b.IsNone) return "-";
        try { return Factions.TryBetween(a, b)?.ToString() ?? "null"; }
        catch (Exception x) { return x.GetType().Name; }
    }

    private void Describe(string label, EntityId e)
    {
        if (e.IsNone) { Info($"{label}: none"); return; }
        string faction;
        try { faction = Creatures.Of(e).Faction.ToString(); }
        catch (Exception x) { faction = $"{x.GetType().Name}: {x.Message}"; }
        string tpl;
        try { tpl = Creatures.Of(e).Template?.Name ?? "(not in the catalog)"; }
        catch (Exception x) { tpl = $"{x.GetType().Name}: {x.Message}"; }
        var size = World.ComponentSize(e, "Faction");
        var raw = World.TryRead<byte>(e, "Faction", out var b) ? b.ToString() : "none";
        string sizes = string.Join(", ", new[] { "Wildlife", "DynamicWildlife", "Animal", "Health", "Actor", "DynamicEnemy01BehaviorState", "SelectedTargets", "CombatTargetActor" }
            .Select(c => $"{c}={World.ComponentSize(e, c)}"));
        Info($"{label} {e}: template {tpl}; exists {World.Exists(e)}; Creatures.Of(e).Faction = {faction}; Faction component {size} B, byte {raw}; " +
             $"template Faction byte {TemplateByte(e, "Faction")}; {sizes}");
    }

    private async Task Run()
    {
        var spawned = new List<EntityId>();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!(World.Available && Lifecycle.IsServerRunning) && sw.Elapsed.TotalSeconds < 300) await Context.Scheduler.NextTick();
            await Wait(5);
            var at = new WorldPosition(3845, 900, 1463);
            EntityId v = default;
            for (var tries = 0; v.IsNone && tries < 60; tries++)
            {
                try { v = await Spawn.Entity("Base_NPC_Townfolk", at); }
                catch (KilnUnavailableException) { await Wait(1); }
            }
            spawned.Add(v);
            var deer = await Spawn.Entity("Animal_Wildlife_T2_Catdeer_AG2", new WorldPosition(at.X + 5, at.Y, at.Z));
            spawned.Add(deer);
            var bunny = await Spawn.Entity("Animal_Wildlife_T2_Bunny_AG2", new WorldPosition(at.X - 5, at.Y, at.Z));
            spawned.Add(bunny);
            var vukah = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(at.X, at.Y, at.Z + 60));
            spawned.Add(vukah);
            await Wait(3);
            Describe("villager", v);
            Describe("vukah", vukah);
            Describe("deer", deer);
            Describe("bunny", bunny);

            var villager = Villagers.Of(v);
            if (villager is null) { Info("no villager"); return; }
            try { Creatures.Of(v).ForceReady(); }
            catch (Exception x) { Info($"ForceReady: {x.Message}"); }
            foreach (var a in new[] { deer, bunny })
                try { Creatures.Of(a).ForceReady(); }
                catch (Exception x) { Info($"ForceReady {a}: {x.Message}"); }
            var r = VillagerCombat.Fight(villager, new VillagerFightOrder.Hold(at, 15));
            Info($"Hold: {r.Ok} {r.Refusal} {r.Reason}");
            for (var i = 0; i < 6; i++)
            {
                await Wait(3);
                var t = Creatures.Of(v).Target;
                var snap = VillagerCombat.Get(villager);
                Info($"Hold +{(i + 1) * 3} s: Creatures.Of(v).Target {t}, snapshot target {snap?.Target}, state {Creatures.Of(v).State} (deer {deer}, bunny {bunny})");
                if (!t.IsNone) Describe("his target on Hold", t);
                if (snap is { Target.IsNone: false } && snap.Target != t) Describe("his snapshot target on Hold", snap.Target);
            }
            r = VillagerCombat.Order(villager, new VillagerFightOrder.Attack(deer));
            Info($"Attack(deer): {r.Ok} {r.Refusal} {r.Reason}");
            for (var i = 0; i < 4; i++)
            {
                await Wait(3);
                var t = Creatures.Of(v).Target;
                Info($"Attack +{(i + 1) * 3} s: Creatures.Of(v).Target {t}, state {Creatures.Of(v).State}");
                if (!t.IsNone) Describe("his target on Attack", t);
            }
            Describe("deer at the end", deer);
            Describe("bunny at the end", bunny);

            // ---- Part 3.2: a Neutral pair on what he holds (Hold: his own pick), then does he drop it, and pick it again? ----
            r = VillagerCombat.Order(villager, new VillagerFightOrder.Hold(at, 15));
            Info($"Hold again: {r.Ok} {r.Refusal} {r.Reason}");
            EntityId held = default;
            for (var i = 0; i < 8 && held.IsNone; i++)
            {
                await Wait(2);
                held = Creatures.Of(v).Target;
            }
            Info($"Hold again: his target {held}; between {Pair(v, held)}");
            if (!held.IsNone)
            {
                try { Factions.RelatePair(v, held, Relation.Neutral, 120); Info($"Factions.RelatePair({v}, {held}, Neutral, 120) set"); }
                catch (Exception x) { Info($"Factions.RelatePair threw {x.GetType().Name}: {x.Message}"); }
                for (var i = 0; i < 10; i++)
                {
                    await Wait(2);
                    Info($"pair +{(i + 1) * 2} s: target {Creatures.Of(v).Target}, state {Creatures.Of(v).State}, between {Pair(v, held)}; status {Factions.Status}");
                }
            }

            // ---- Part 2: the harvest swing from the item's data, played on the villager ----
            foreach (var name in new[] { "Tool_T1_Axe_Scrap_Grassland", "Tool_T1_Pickaxe_Scrap_Grassland", "Tool_T7_Axe_Celesthium_Ancientlands", "Tool_T7_Pickaxe_Celesthium_Ancientlands", "Weapon_T1_1H_Sword_01" })
            {
                try
                {
                    var item = Content.Items.Get(name);
                    var swing = item is null ? null : Abilities.HarvestSequenceOf(new ItemId(item.Id));
                    var seqName = swing is { } g ? Content.Sequences.Get(g)?.Name : null;
                    Info($"HarvestSequenceOf({name}) = {swing?.ToString() ?? "null"} ({seqName ?? "-"})");
                }
                catch (Exception x) { Info($"HarvestSequenceOf({name}) threw {x.GetType().Name}: {x.Message}"); }
            }
            foreach (var seq in new[] { "Mine_Chop_Tree_Interaction1", "Mine_Terraforming_Ore_Interaction_StoneMining" })
            {
                try
                {
                    var g = Content.Sequences.Get(seq)?.Guid;
                    var played = g is { } guid && Abilities.PlaySequence(v, guid);
                    await Wait(0.3);
                    var now = Abilities.SequenceOf(v);
                    Info($"PlaySequence(villager, {seq} {g}) = {played}; running {now?.Sequence:x8} (want {(g is { } gg ? Abilities.IdOf(gg) : 0):x8})");
                    await Wait(3);
                    Info($"3 s after {seq}: villager exists {World.Exists(v)}, health {Combat.GetHealth(v)?.Current}");
                }
                catch (Exception x) { Info($"PlaySequence {seq} threw {x.GetType().Name}: {x.Message}"); }
            }
        }
        catch (Exception e)
        {
            Info($"the run threw: {e}");
        }
        finally
        {
            foreach (var e in spawned) if (!e.IsNone) Spawn.Destroy(e);
            Info("done");
        }
    }
}
