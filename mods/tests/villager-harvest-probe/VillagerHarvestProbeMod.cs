// SPDX-License-Identifier: MIT
// Lab probe (b-villager-harvest, 12-14): a combat villager (Base_NPC_Townfolk, staged as in wildlife-faction-probe) plays the
// tools' harvest swings, Abilities.HarvestSequenceOf of the T1 and T7 axe and pickaxe, and (a control) the tool combat chain that
// already animates. While each plays, every tick, his ServerAnimationGraphInput is read: the state id the game asks his graph for
// (animationStateId) and the WantsToMove bool the pickaxe's MineOre pose selects on. Each id seen is checked against the served
// villager graph (PlayerAnimStates.VillagerEnters, internal, by reflection), with his actor state bits Grounded, Mining and
// InRangeCombat (Actor.currentState; the chop requires Grounded, MineOre needs Mining and not InRangeCombat). Then two diagnostics:
// Mine_Chop_Tree_Interaction3 (no trigger requirement, the same states as the chop), the chop with Grounded written on him, and
// the pickaxe swing with Mining written on him (does the game's Mining -> MineOre run for a villager).
// Twice: as a plain villager with the combat body, then on Hold. Lines "harvest-probe: ..."; ends "harvest-probe: done".
using System.Reflection;
using Kiln;

namespace VillagerHarvestProbe;

public sealed class VillagerHarvestProbeMod : Mod
{
    private const string Villager = "game:base_npc_townfolk";
    // keen::ecs::ServerAnimationGraphInput, the game's reflection on 27235125 (1104 B): BaseAnimationGraphInput.animationInputs at 0x10,
    // whose boolInputs (StaticArray<AnimationGraphBoolInput, 17>, 8 B each: the input hash, then the value at +4) are at +0xc0;
    // animationStateId at 0x22c, retriggerCount at 0x230.
    private const string Input = "ServerAnimationGraphInput";
    private const int InputSize = 1104, StateIdAt = 0x22c, RetriggerAt = 0x230, BoolsAt = 0x10 + 0xc0, BoolCount = 17;
    private const uint WantsToMove = 0x0D5E0B74;  // locomotion_animation: DynamicLocomotion.flags WantsToMove
    // the harvest swing's states: Mine_Wood_Loop and Mine_Wood_End (the chop's SetAnimationEvents), MineOre (locomotion_animation while Mining)
    private static readonly (uint Id, string Name)[] Watched = [(0xE62F5023, "Mine_Wood_Loop"), (0x2003695A, "Mine_Wood_End"), (0x6390DE69, "MineOre"),
                                                                (0x1490BED7, "Idle"), (0x5D8FED2B, "Idle_Combat")];

    private void Info(string what) => Log.Info($"harvest-probe: {what}");

    public override void OnBoot(BootContext boot)
    {
        // the lab readiness switch (kiln/data/kiln.creatures/force-ready): this probe is a lab mod, never in a player's game
        try
        {
            var data = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Context.DataDirectory))!;
            var dir = Path.Combine(data, "kiln.creatures");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "force-ready"), "");
        }
        catch (Exception x) { Info($"force-ready not written: {x.Message}"); }

        var staged = BootDefinitions.For(boot).Define("lab", new VillagerCombatBlock { Villagers = [Villager] });
        if (!staged.Ok) throw new InvalidOperationException($"harvest-probe: the block was not staged: {staged.Reason}");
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

    // PlayerAnimStates' internal villager contract (Kiln.PlayerAnim), by reflection: a lab probe only
    private static Type? Anim => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Kiln.PlayerAnimStates")).FirstOrDefault(t => t != null);
    private static object? Internal(string name) =>
        Anim?.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
    private static string Enters(uint id)
    {
        var m = Anim?.GetMethod("VillagerEnters", BindingFlags.Static | BindingFlags.NonPublic);
        return m is null ? "?" : (bool)m.Invoke(null, [id])! ? "enters" : "NOT entered";
    }

    private readonly record struct Sample(uint State, uint Retrigger, int Moving, uint Sequence, string Flags);

    // keen::ecs::Actor.currentState (u64, bit = keen::actor::StateFlag), from the game's reflection
    private static (int At, int Grounded, int Mining, int RangeCombat)? _actor;
    private static (int At, int Grounded, int Mining, int RangeCombat)? ActorLayout()
    {
        if (_actor is { } a) return a;
        if (GameTypes.Find("keen::ecs::Actor")?.Field("currentState") is not { } f || f.Type.Size != 8) return null;
        var flags = GameTypes.Find("keen::actor::StateFlag")?.EnumValues;
        int Bit(string n) => flags?.Where(v => v.Name == n).Select(v => (int)v.Value).DefaultIfEmpty(-1).First() ?? -1;
        if (flags is null || Bit("Grounded") < 0 || Bit("Mining") < 0) return null;
        return _actor = (f.Offset, Bit("Grounded"), Bit("Mining"), Bit("InRangeCombat"));
    }
    private static ulong? ActorState(EntityId v) =>
        ActorLayout() is { } l && World.ReadBytes(v, "Actor") is { } b && b.Length >= l.At + 8 ? BitConverter.ToUInt64(b, l.At) : null;
    private static string Flags(EntityId v)
    {
        if (ActorLayout() is not { } l || ActorState(v) is not { } st) return "?";
        bool On(int bit) => bit >= 0 && (st & (1UL << bit)) != 0;
        return $"{(On(l.Grounded) ? "G" : "-")}{(On(l.Mining) ? "M" : "-")}{(On(l.RangeCombat) ? "R" : "-")}";
    }
    private static void SetBit(EntityId v, Func<(int At, int Grounded, int Mining, int RangeCombat), int> which, bool on)
    {
        if (ActorLayout() is not { } l || ActorState(v) is not { } st) return;
        var bit = which(l);
        if (bit is < 0 or >= 64) return;
        var want = on ? st | (1UL << bit) : st & ~(1UL << bit);
        if (want != st) World.WriteRaw(v, "Actor", l.At, want);
    }

    private static Sample? Read(EntityId v)
    {
        var b = World.ReadBytes(v, Input);
        if (b is null || b.Length != InputSize) return null;
        var state = BitConverter.ToUInt32(b, StateIdAt);
        var retrigger = BitConverter.ToUInt32(b, RetriggerAt);
        var moving = -1;
        for (var i = 0; i < BoolCount; i++)
            if (BitConverter.ToUInt32(b, BoolsAt + i * 8) == WantsToMove) moving = b[BoolsAt + i * 8 + 4];
        var seq = Abilities.SequenceOf(v) is { } s ? s.Sequence : 0u;
        return new Sample(state, retrigger, moving, seq, Flags(v));
    }

    private static string Name(uint id) => Watched.FirstOrDefault(w => w.Id == id).Name ?? "";

    // Plays `sequence` on him and reads his graph input every tick for `seconds`: the timeline of changes, then each state id seen,
    // with what the served villager graph says about it.
    private async Task Play(string label, EntityId v, Guid sequence, double seconds = 2.5, bool grounded = false, bool mining = false)
    {
        if (grounded) SetBit(v, l => l.Grounded, true);
        if (mining) SetBit(v, l => l.Mining, true);
        var before = Read(v);
        var played = Abilities.PlaySequence(v, sequence);
        var want = Abilities.IdOf(sequence);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var line = new List<string>();
        var seen = new Dictionary<uint, (double First, int Ticks)>();
        Sample? last = null;
        var ticks = 0;
        var seqTicks = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (grounded) SetBit(v, l => l.Grounded, true);
            if (mining) SetBit(v, l => l.Mining, true);
            var s = Read(v);
            ticks++;
            if (s is { } x)
            {
                if (x.Sequence == want) seqTicks++;
                seen[x.State] = seen.TryGetValue(x.State, out var e) ? (e.First, e.Ticks + 1) : (sw.Elapsed.TotalSeconds, 1);
                if (last is not { } l || l.State != x.State || l.Moving != x.Moving || l.Sequence != x.Sequence || l.Flags != x.Flags)
                    line.Add($"+{sw.Elapsed.TotalSeconds:0.00}s state {x.State:x8}{(Name(x.State) is { Length: > 0 } n ? " " + n : "")} moving {x.Moving} seq {x.Sequence:x8} actor {x.Flags}");
                last = x;
            }
            await Context.Scheduler.NextTick();
        }
        if (grounded) SetBit(v, l => l.Grounded, false);
        if (mining) SetBit(v, l => l.Mining, false);
        Info($"{label}: PlaySequence({sequence} = {want:x8}) = {played}; before: state {before?.State:x8} moving {before?.Moving} actor {before?.Flags}; {ticks} ticks, the sequence ran {seqTicks}");
        Info($"{label}: timeline: {string.Join(" | ", line)}");
        foreach (var (id, (first, n)) in seen.OrderBy(k => k.Value.First))
            Info($"{label}: state {id:x8} {Name(id)} from +{first:0.00}s for {n} tick(s): the villager graph {Enters(id)} on it");
    }

    private async Task Swings(string phase, EntityId v)
    {
        foreach (var name in new[] { "Tool_T1_Axe_Scrap_Grassland", "Tool_T1_Pickaxe_Scrap_Grassland", "Tool_T7_Axe_Celesthium_Ancientlands",
                                     "Tool_T7_Pickaxe_Celesthium_Ancientlands" })
        {
            try
            {
                var item = Content.Items.Get(name);
                var swing = item is null ? null : Abilities.HarvestSequenceOf(new ItemId(item.Id));
                var seqName = swing is { } g ? Content.Sequences.Get(g)?.Name : null;
                Info($"{phase}: HarvestSequenceOf({name}) = {swing?.ToString() ?? "null"} ({seqName ?? "-"})");
                if (swing is { } s) await Play($"{phase} {name} {seqName}", v, s);
            }
            catch (Exception x) { Info($"{phase}: {name} threw {x.GetType().Name}: {x.Message}"); }
            await Wait(1.5);
        }
        if (Content.Sequences.Get("Attack_Player_2H_Tool_Combat_Chain_1")?.Guid is { } chain)
            await Play($"{phase} control Attack_Player_2H_Tool_Combat_Chain_1", v, chain);
        await Wait(1.5);
        // diagnostics: the chop's states from a chop with no trigger requirement, then the chop with Grounded written on him
        if (Content.Sequences.Get("Mine_Chop_Tree_Interaction3")?.Guid is { } chop3)
            await Play($"{phase} diag Mine_Chop_Tree_Interaction3", v, chop3);
        await Wait(1.5);
        if (Content.Sequences.Get("Mine_Chop_Tree_Interaction1")?.Guid is { } chop1)
            await Play($"{phase} diag Mine_Chop_Tree_Interaction1 with Grounded written", v, chop1, grounded: true);
        await Wait(1.5);
        if (Content.Sequences.Get("Mine_Terraforming_Ore_Interaction_StoneMining")?.Guid is { } ore)
            await Play($"{phase} diag Mine_Terraforming_Ore_Interaction_StoneMining with Mining written", v, ore, mining: true);
        await Wait(1.5);
    }

    private async Task Run()
    {
        var spawned = new List<EntityId>();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!(World.Available && Lifecycle.IsServerRunning) && sw.Elapsed.TotalSeconds < 300) await Context.Scheduler.NextTick();
            await Wait(5);
            Info($"villager graph: {Internal("VillagerGraph")}, hash {Internal("VillagerGraphHash")}; " +
                 string.Join(", ", Watched.Select(w => $"{w.Name} {w.Id:x8} {Enters(w.Id)}")));
            var at = new WorldPosition(3845, 900, 1463);
            EntityId v = default;
            for (var tries = 0; v.IsNone && tries < 60; tries++)
            {
                try { v = await Spawn.Entity("Base_NPC_Townfolk", at); }
                catch (KilnUnavailableException) { await Wait(1); }
            }
            spawned.Add(v);
            try { Creatures.Of(v).ForceReady(); }
            catch (Exception x) { Info($"ForceReady: {x.Message}"); }
            await Wait(4);
            Info($"villager {v}: {Input} {World.ComponentSize(v, Input)} B (want {InputSize}); now state {Read(v)?.State:x8} moving {Read(v)?.Moving}; " +
                 $"actor layout {ActorLayout()?.ToString() ?? "none"}, bits {Flags(v)}");

            // 1. a villager with the combat body, no fight order
            await Swings("plain", v);

            // 2. on Hold at his spot (his enemy brain; no enemy near)
            var villager = Villagers.Of(v);
            if (villager is null) { Info("no villager"); return; }
            var r = VillagerCombat.Fight(villager, new VillagerFightOrder.Hold(at, 15));
            Info($"Hold: {r.Ok} {r.Refusal} {r.Reason}");
            await Wait(4);
            Info($"on Hold: now state {Read(v)?.State:x8} moving {Read(v)?.Moving}, creature state {Creatures.Of(v).State}");
            await Swings("hold", v);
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
