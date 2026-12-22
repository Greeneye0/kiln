// SPDX-License-Identifier: MIT
// Late calls into Kiln.Creatures' spawns and per-mod lists (Kiln 1.0, the late-call plan's R3): Creatures.Spawn, a variant
// spawn that lands after its mod's unload began, CreatureRanks.AddElite/AddNotElite and Villagers.AppearedOrPresent. A late
// call is code of a mod that already unloaded (its thread, a timer, an await) that still calls Kiln: it must change nothing,
// keep nothing of the mod and subscribe nothing on the retired mod.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class CreaturesLateSpawnTests
{
    private static readonly WorldPosition At = new(20, 0, 20);

    private static ulong _owner = 0x7a00;
    private static ModContext TestMod(string id) =>
        new(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), new Logger(0), Path.GetTempPath()) { Owner = Interlocked.Increment(ref _owner) };

    private static T As<T>(ModContext mod, Func<T> body)
    {
        var outer = ModContext.CurrentMod;
        var flow = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return body(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(flow);
        }
    }

    private static KilnHarness Start()
    {
        var kiln = new KilnHarness();
        kiln.Spawned.AddTemplate("Enemy_Test_Base", TemplateKind.Creature, "Base");
        kiln.Step(2);
        return kiln;
    }

    // Spawned before 1.0, and with DespawnOnUnload false the creature stayed with nobody to take it away.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_spawns_no_creature_and_answers_none()
    {
        using var kiln = Start();
        var other = TestMod("late-spawn-other");
        using var variant = As(other, () => CreatureVariants.Register(new CreatureVariant { Id = "late-spawn-other:alpha", Base = "Enemy_Test_Base", Level = 4 }));
        var old = TestMod("late-spawn");
        var answers = new List<EntityId>();
        // on the harness's tick thread: the OnTick shape is the retired instance on the tick (Kiln running its code as it
        // unloads), which passes the tick check and spawns nothing (33.23 spawned there); NullUnderFlow is its own thread, a
        // timer or an await: nothing, no throw. DeadOnWorker, the retired instance on a worker: 33.23's tick refusal.
        var refusals = new List<string>();
        kiln.Run(() =>
        {
            foreach (var what in new[] { "Enemy_Test_Base", "late-spawn-other:alpha" })
                foreach (var despawn in new[] { true, false })
                {
                    LateCalls.LateCall(old, () =>
                    {
                        var spawn = Creatures.Spawn(what, At, options: new CreatureSpawnOptions { DespawnOnUnload = despawn });
                        Assert.True(spawn.IsCompletedSuccessfully);
                        lock (answers) answers.Add(spawn.Result);
                    }, () => kiln.Spawned.Calls.Count(), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow, refused: static _ => false);
                    LateCalls.LateCall(old, () => Creatures.Spawn(what, At, options: new CreatureSpawnOptions { DespawnOnUnload = despawn }),
                        () => kiln.Spawned.Calls.Count(), LateCallShapes.DeadOnWorker,
                        refused: static e => e is InvalidOperationException { Message: "Creatures.Spawn must be called on the tick thread (use Scheduler.Post)" });
                    refusals.Add(RetiredInstance.Try(() => RetiredInstance.OnWorker(old, () =>
                        $"{Creatures.Spawn(what, At, options: new CreatureSpawnOptions { DespawnOnUnload = despawn }).Status}")));
                }
        });
        Assert.Equal(8, answers.Count);
        Assert.All(answers, a => Assert.Equal(EntityId.None, a));
        Assert.Equal(Enumerable.Repeat("InvalidOperationException: Creatures.Spawn must be called on the tick thread (use Scheduler.Post)", 4), refusals);
        Assert.Equal(0, kiln.Spawned.Calls.Count());
        other.Retire();
    }

    // What Creatures.Spawn refuses before kiln.spawn is asked, the retired instance's own call is told as 33.23 told it (a throw
    // for null, else a faulted task), the same as a live mod; nothing spawns, and no line says it did nothing. A name only
    // kiln.spawn can refuse is not asked for: none.
    [Fact]
    public void The_retired_instances_spawn_gets_33_23s_refusals_of_a_name_and_spawns_nothing()
    {
        using var kiln = Start();
        ModAttribution.ForgetLogged();
        var other = TestMod("retired-spawn-other");
        using var variant = kiln.Run(() => As(other, () => CreatureVariants.Register(new CreatureVariant { Id = "retired-spawn:gone", Base = "Enemy_Test_Base" })));
        var entry = CreatureVariants.EntryOf("retired-spawn:gone")!;  // as a pack's variant whose clone never loaded
        entry.Variant = new CreatureVariant { Id = "retired-spawn:gone", Base = "Enemy_Not_Loaded" };
        entry.BaseId = Guid.Empty;
        string[] names = [null!, "", " ", Guid.Empty.ToString(), "retired-spawn:gone"];
        string[] Answers(ModContext mod) => kiln.Run(() => names.Select(n => RetiredInstance.Try(() => RetiredInstance.Under(mod, () =>
        {
            var task = Creatures.Spawn(n, At);
            return task.IsFaulted ? $"faulted {task.Exception!.InnerException!.GetType().Name}: {task.Exception.InnerException.Message}" : $"{task.Result}";
        }))).ToArray());

        var live = TestMod("retired-spawn-live");
        var old = TestMod("retired-spawn");
        old.Retire();
        var before = kiln.Spawned.Calls.Count;
        var expected = Answers(live);
        Assert.Equal(
        [
            "ArgumentNullException: Value cannot be null. (Parameter 'key')",
            "faulted ArgumentException: The value cannot be an empty string or composed entirely of whitespace. (Parameter 'template')",
            "faulted ArgumentException: The value cannot be an empty string or composed entirely of whitespace. (Parameter 'template')",
            "faulted ArgumentException: empty template GUID (Parameter 'template')",
            "faulted SpawnException: variant retired-spawn:gone: base template 'Enemy_Not_Loaded' is not loaded",
        ], expected);
        Assert.Equal(expected, Answers(old));
        const string line = "retired-spawn: Creatures.Spawn was called after the mod unloaded, so it did nothing";
        Assert.Empty(kiln.FindLogs(line));
        Assert.Equal(EntityId.None, kiln.Run(() => RetiredInstance.Under(old, () => Creatures.Spawn("Enemy_Unknown", At).Result)));
        Assert.Single(kiln.FindLogs(line));
        Assert.Equal(before, kiln.Spawned.Calls.Count);
        live.Retire();
        other.Retire();
    }

    // DespawnOnUnload false, the mod's own variant, and the mod's unload inside the spawn's handlers (Kiln's own handler: no
    // mod owns it). The creature stays, as the mod asked, but nothing of the gone mod's variant is applied to it: no record,
    // no saved mark, no CreatureVariantAppliedEvent (its layers were already refused one by one).
    [Fact]
    public void A_variant_spawn_whose_mod_unloads_while_it_lands_applies_nothing_of_the_variant()
    {
        using var kiln = Start();
        var mod = TestMod("late-mid-variant");
        using var registered = As(mod, () => CreatureVariants.Register(new CreatureVariant { Id = "late-mid-variant:alpha", Base = "Enemy_Test_Base", Level = 9 }));
        var applied = 0;
        var seen = kiln.Run(() => Events.On<CreatureVariantAppliedEvent>(_ => applied++));
        var retire = kiln.Run(() => Events.On<EntitySpawnedEvent>(_ => mod.Retire()));
        var spawn = kiln.Run(() => As(mod, () => Creatures.Spawn("late-mid-variant:alpha", At, options: new CreatureSpawnOptions { DespawnOnUnload = false })));
        kiln.Run(retire.Dispose);
        kiln.Step(2);
        kiln.Run(seen.Dispose);

        Assert.False(mod.Alive);
        Assert.True(spawn.IsCompletedSuccessfully, spawn.Exception?.ToString());
        Assert.Contains(spawn.Result, kiln.Spawned.All.Select(s => s.Entity));  // DespawnOnUnload false: it stays
        Assert.Equal(0, applied);
        Assert.Equal(0, mod.RetiringHandlers);
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_counts_no_elite_pattern()
    {
        using var kiln = Start();
        CreatureRanks.ResetForTest();
        var template = new CreatureTemplate(Guid.NewGuid(), "Enemy_Late_Brute", "", CreatureKind.Enemy, CreatureFlags.Catalog, Faction.None,
            1, 1, 0, Guid.Empty, Guid.Empty, 0, 0, 1, 1, Guid.Empty, Guid.Empty);
        var old = TestMod("late-ranks");
        LateCalls.LateCall(old, () => _ = CreatureRanks.AddElite("Enemy_Late_*"), () => CreatureRanks.IsElite(template), refused: static _ => false);
        LateCalls.LateCall(old, () => CreatureRanks.AddNotElite("Enemy_Late_*").Dispose(), () => CreatureRanks.IsElite(template), refused: static _ => false);
        Assert.False(CreatureRanks.IsElite(template));
        // a loaded mod still adds its patterns, and its unload takes them away
        var next = TestMod("late-ranks");
        As(next, () => CreatureRanks.AddElite("Enemy_Late_*"));
        Assert.True(CreatureRanks.IsElite(template));
        next.Retire();
        Assert.False(CreatureRanks.IsElite(template));
        CreatureRanks.ResetForTest();
    }

    [Fact]
    public void A_late_call_of_an_unloaded_mod_subscribes_no_villager_arrival_handler()
    {
        using var kiln = Start();
        var old = TestMod("late-arrivals");
        kiln.Run(() => LateCalls.LateCall(old, () => Villagers.AppearedOrPresent += _ => { }, () => Villagers.ArrivalModsForTest, refused: static _ => false));
        Assert.Equal(0, old.RetiringHandlers);
    }
}
