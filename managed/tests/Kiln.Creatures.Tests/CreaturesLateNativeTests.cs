// SPDX-License-Identifier: MIT
// Late calls into Kiln.Creatures members that write straight to kiln.creatures (Kiln 1.0, the late-call plan's R3), over a
// fake table that counts the writes: CreatureRef.SetPhase, its Features.Reset and Resistance.Reset, Arsenals.JobHandler and
// Is.Job/Act.Job. A late call is code of a mod that already unloaded (its thread, a timer, an await): it writes nothing and
// throws nothing new. The retired instance's own call (Kiln running its code as it unloads, the instance on the thread) gets
// 0.2.0-dev.33.23's checks (on a worker its tick refusal) and then writes nothing (late calls R6).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]  // puts a table of its own in CreaturesNative, as UnreadableValueTests does
public sealed unsafe class CreaturesLateNativeTests
{
    private static int _phases, _jobs, _resets;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakePhaseSet(uint e, uint phase)
    {
        Interlocked.Increment(ref _phases);
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeJobHandler(ulong owner, uint id, void* function, void* user)
    {
        Interlocked.Increment(ref _jobs);
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint FakeReleaseOwner(ulong owner) => 0;  // the unload's own cleanup (Creatures.Retire)

    // every other write a CreatureRef member makes (the retired instance's own call must make none of them)
    private static int _writes;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeTargetPrefer(ulong owner, uint e, uint target, float seconds) => Write();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSet(ulong owner, uint e, uint field, uint index, CreaturesNative.Value* v) => Write();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAiSet(ulong owner, uint e, NativeStr c, NativeStr p, NativeStr v) => Write();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAiReset(ulong owner, uint e, NativeStr c, NativeStr p, uint* n) => Write();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSwitch(ulong owner, uint e, uint on) => Write();  // SetReady, AiSwitch

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeCommand(CreaturesNative.Command* c) => Write();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeAttackOverride(ulong owner, uint e, CreaturesNative.AttackOverride* a) => Write();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSwitchGet(uint e, uint* on)
    {
        if (on != null) *on = 1;
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeInspect(uint e, CreaturesNative.Info* i) => CreaturesNative.NotFound;  // no creature: Stay's throw

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FakeRulesPump(uint flags) { }  // a mod's rule code unbinding at its unload sets the pump

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeConditionClear(uint slot) => CreaturesNative.Ok;  // and clears its conditions' slots

    private static int Write()
    {
        Interlocked.Increment(ref _writes);
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReset(ulong owner, uint e, uint field, uint index, uint* n)
    {
        Interlocked.Increment(ref _resets);
        if (n != null) *n = 0;
        return CreaturesNative.Ok;
    }

    private static void WithFakeTable(Action<KilnHarness, EntityId> run)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
        var table = (CreaturesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CreaturesNative.Table));
        ((uint*)table)[0] = (uint)sizeof(CreaturesNative.Table);
        ((uint*)table)[1] = 1;
        table->RulesPhaseSet = &FakePhaseSet;
        table->RulesJobHandler = &FakeJobHandler;
        table->Reset = &FakeReset;
        table->ReleaseOwner = &FakeReleaseOwner;
        table->TargetPrefer = &FakeTargetPrefer;
        table->Set = &FakeSet;
        table->AiSet = &FakeAiSet;
        table->AiReset = &FakeAiReset;
        table->SetReady = &FakeSwitch;
        table->AiSwitch = &FakeSwitch;
        table->AiSwitchGet = &FakeSwitchGet;
        table->SendCommand = &FakeCommand;
        table->SetAttackOverride = &FakeAttackOverride;
        table->Inspect = &FakeInspect;
        table->RulesPump = &FakeRulesPump;
        table->RulesConditionClear = &FakeConditionClear;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        _phases = _jobs = _resets = _writes = 0;
        try
        {
            Swap(typeof(CreaturesNative), "_t", Pointer.Box(table, typeof(CreaturesNative.Table*)));
            Swap(typeof(Creatures), "_listening", 1);
            kiln.Run(() => run(kiln, e));  // on the harness's tick thread: the OnTick shape passes the tick check
        }
        finally
        {
            for (var i = restore.Count - 1; i >= 0; i--) restore[i].Field.SetValue(null, restore[i].Was);
            NativeMemory.Free(table);
        }
    }

    // Exactly the tick refusal of api (the retired instance's own call on a worker, as in 0.2.0-dev.33.23).
    private static Func<Exception, bool> TickRefusal(string api) =>
        e => e is InvalidOperationException && e.Message == RetiredInstance.TickRefusal(api);

    private static ulong _owner = 0x7c00;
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

    // SetPhase had no owner check: a late call set the phase (and posted CreatureChangedEvent naming the gone mod).
    [Fact]
    public void A_late_call_of_an_unloaded_mod_sets_no_phase() => WithFakeTable((kiln, e) =>
    {
        var old = TestMod("late-phase");
        var kept = As(old, () => Creatures.Of(e));  // a handle the mod kept, used after its unload
        foreach (var call in new Action[] { () => kept.SetPhase("late-phase:angry"), () => Creatures.Of(e).SetPhase("late-phase:angry") })
        {
            LateCalls.LateCall(old, call, () => Volatile.Read(ref _phases), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow, refused: static _ => false);
            LateCalls.LateCall(old, call, () => Volatile.Read(ref _phases), LateCallShapes.DeadOnWorker, refused: TickRefusal("CreatureRef.SetPhase"));
            Assert.Equal("InvalidOperationException: " + RetiredInstance.TickRefusal("CreatureRef.SetPhase"), RetiredInstance.Try(() => RetiredInstance.OnWorker(old, call)));
        }
        Assert.Equal(0, _phases);
        // a loaded mod still sets it
        var next = TestMod("late-phase");
        As(next, () => { Creatures.Of(e).SetPhase("late-phase:angry"); return 0; });
        Assert.Equal(1, _phases);
        next.Retire();
    });

    // The public Features.Reset and Resistance.Reset went straight to the internal reset: with a kept handle it reset under
    // the gone mod's owner; with a handle made late it threw "call it from mod code".
    [Fact]
    public void A_late_call_of_an_unloaded_mod_resets_nothing() => WithFakeTable((kiln, e) =>
    {
        var old = TestMod("late-reset");
        var kept = As(old, () => Creatures.Of(e));
        foreach (var call in new Action[]
                 {
                     () => kept.Features.Reset(), () => kept.Resistance.Reset(DamageKind.Physical),
                     () => Creatures.Of(e).Features.Reset(), () => Creatures.Of(e).Resistance.Reset(DamageKind.Physical),
                 })
        {
            LateCalls.LateCall(old, call, () => Volatile.Read(ref _resets), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow, refused: static _ => false);
            LateCalls.LateCall(old, call, () => Volatile.Read(ref _resets), LateCallShapes.DeadOnWorker, refused: TickRefusal("CreatureRef.Reset"));
            Assert.Equal("InvalidOperationException: " + RetiredInstance.TickRefusal("CreatureRef.Reset"), RetiredInstance.Try(() => RetiredInstance.OnWorker(old, call)));
        }
        Assert.Equal(0, _resets);
    });

    // With no mod on its thread, JobHandler threw "must be called from a mod"; Is.Job and Act.Job keep their refusal (they
    // make a value: there is nothing to answer instead), now saying that the mod has unloaded.
    [Fact]
    public void A_late_call_of_an_unloaded_mod_registers_no_job_handler_and_throws_nothing_new() => WithFakeTable((kiln, e) =>
    {
        var old = TestMod("late-job");
        // JobHandler throws nothing at all; Is.Job and Act.Job only a kept refusal, never the old "must be called from a mod
        // (on the tick thread or in OnLoad)" (which the default check would pass for its "tick thread")
        LateCalls.LateCall(old, () => Arsenals.JobHandler(7, 1), () => Volatile.Read(ref _jobs), LateCallShapes.OnTick | LateCallShapes.NullUnderFlow, refused: _ => false);
        // the retired instance on a worker: 33.23's tick refusal, nothing registered
        LateCalls.LateCall(old, () => Arsenals.JobHandler(7, 1), () => Volatile.Read(ref _jobs), LateCallShapes.DeadOnWorker, refused: TickRefusal("Arsenals.JobHandler"));
        Assert.Equal("InvalidOperationException: " + RetiredInstance.TickRefusal("Arsenals.JobHandler"), RetiredInstance.Try(() => RetiredInstance.OnWorker(old, () => Arsenals.JobHandler(7, 1))));
        static bool Kept(Exception e) => LateCalls.IsKeptRefusal(e) && !e.Message.Contains("must be called from a mod", StringComparison.Ordinal);
        LateCalls.LateCall(old, () => _ = Is.Job(7), refused: Kept);
        LateCalls.LateCall(old, () => _ = Act.Job(7), refused: Kept);
        Assert.Equal(0, _jobs);
        var next = TestMod("late-job");
        As(next, () => { Arsenals.JobHandler(7, 1); return 0; });
        Assert.Equal(1, _jobs);
        next.Retire();
    });

    // The retired instance's own call (Kiln running the mod's code as it unloads, the instance on the thread) through the
    // handle it kept (review3 For R6 B12, C16): 0.2.0-dev.33.23 began these members with Creatures.Tick (kiln.creatures
    // loaded, the tick thread), then made their argument checks and reads (ForgetTarget's target and kiln.creatures' call,
    // Ai.Set's path, Stay's read of the creature) and then wrote under the mod's owner, which is revoked after its Retiring
    // handlers. 1.0 makes the same checks, each throwing as there, and then writes nothing, logged once per member
    // (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void The_retired_instances_CreatureRef_calls_get_33_23s_checks_and_throws_and_then_write_nothing() => WithFakeTable((kiln, e) =>
    {
        var old = TestMod("retired-ref");
        var kept = As(old, () => Creatures.Of(e));
        var other = new EntityId(4242);  // a target id: nothing reads it before the write
        (string Api, Action Call)[] members =
        [
            ("CreatureRef.PreferTarget", () => kept.PreferTarget(other)),
            ("CreatureRef.ReleaseTarget", () => kept.ReleaseTarget()),
            ("CreatureRef.ForgetTarget", () => kept.ForgetTarget(other)),
            ("CreatureRef.ForgetTarget", () => kept.ForgetTarget(EntityId.None)),
            ("CreatureRef.Reset", () => kept.Reset()),
#pragma warning disable KILNX001  // ForceReady is for evaluation: its late call is what is tested
            ("CreatureRef.ForceReady", () => kept.ForceReady()),
#pragma warning restore KILNX001
            ("CreatureRef.AiEnabled", () => kept.AiEnabled = false),
            ("CreatureRef", () => kept.Level = 5),
            ("Ai.Set", () => kept.Ai.Set("Enemy01BehaviorState.Aggressive", "true")),
            ("Ai.Set", () => kept.Ai.Set(null!, "true")),
            ("Ai.Reset", () => kept.Ai.Reset()),
            ("Creature command", () => kept.Command.Attack(other)),
            ("CreatureRef.Inspect", () => kept.Command.Stay()),
        ];
        old.Retire();
        var onTick = members.Select(m => RetiredInstance.Try(() => As(old, () => { m.Call(); return 0; }))).ToList();
        var onWorker = members.Select(m => RetiredInstance.Try(() => RetiredInstance.OnWorker(old, m.Call))).ToList();
        Assert.Equal(
        [
            "done", "done",
            "KilnUnavailableException: kiln.creatures is not available: CreatureRef.ForgetTarget: this kiln.creatures is older than the call (since 0.2.0-dev.33.2)",
            "ArgumentException: CreatureRef.ForgetTarget: a target, not EntityId.None (Parameter 'target')",
            "done", "done", "done", "done", "done",
            "NullReferenceException: Object reference not set to an instance of an object.",
            "done", "done",
            $"KeyNotFoundException: entity {e}: no such entity",
        ], onTick);
        Assert.Equal(members.Select(m => "InvalidOperationException: " + RetiredInstance.TickRefusal(m.Api)), onWorker);
        Assert.Equal(0, Volatile.Read(ref _writes));
        foreach (var api in new[] { "CreatureRef.PreferTarget", "CreatureRef.ReleaseTarget", "CreatureRef.Reset", "CreatureRef.ForceReady",
                     "CreatureRef.AiEnabled", "CreatureRef.Level", "Ai.Set", "Ai.Reset", "CreatureCommands.Attack" })
            Assert.Single(kiln.FindLogs($"retired-ref: {api} was called after the mod unloaded, so it did nothing"));
        // a loaded mod's handle still writes
        var next = TestMod("retired-ref");
        As(next, () => { Creatures.Of(e).ReleaseTarget(); return 0; });
        Assert.Equal(1, Volatile.Read(ref _writes));
        next.Retire();
    });

    // The retired instance's own Arsenals.Define and Extend and Villager.SetRanges and ResetRanges (review3 For R6 C17):
    // 0.2.0-dev.33.23 made their checks (the arguments; kiln.creatures loaded and new enough; the tick thread of the first
    // write) and then wrote under the mod's owner, which is revoked after its Retiring handlers. 1.0 makes the same checks,
    // each throwing as there, and then writes nothing, logged once per member (DECISIONS "Late calls R6", rule (b)).
    [Fact]
    public void The_retired_instances_arsenals_and_ranges_get_33_23s_checks_and_throws_and_then_write_nothing() => WithFakeTable((kiln, e) =>
    {
        var old = TestMod("retired-arsenal");
        var villager = new Villager(e, 7);
        var arsenal = Guid.Parse("5c1a7e00-0000-4000-8000-0000000a75e1");
        (string Api, Func<string> Call)[] members =
        [
            ("Arsenals", () => $"removed {Arsenals.Define("blades", new ArsenalSpec()).Removed}"),
            ("Arsenals", () => $"removed {Arsenals.Define("blades", null!).Removed}"),
            ("Arsenals", () => $"removed {Arsenals.Define("blades", new ArsenalSpec { Attacks = [new ArsenalAttack()] }).Removed}"),
            ("Arsenals", () => $"removed {Arsenals.Extend(arsenal, new ArsenalSpec()).Removed}"),
            ("Ai.Set", () => { villager.SetRanges(bed: 40); return "done"; }),
            ("Ai.Set", () => { villager.SetRanges(bed: 0); return "done"; }),
            ("", () => { villager.SetRanges(); return "done"; }),
            ("Ai.Reset", () => { villager.ResetRanges(); return "done"; }),
        ];
        old.Retire();
        var onTick = members.Select(m => RetiredInstance.Try(() => As(old, m.Call))).ToList();
        var onWorker = members.Select(m => RetiredInstance.Try(() => RetiredInstance.OnWorker(old, m.Call))).ToList();
        const string NullSpec = "ArgumentNullException: Value cannot be null. (Parameter 'spec')";
        const string Unnamed = "ArgumentException: a new attack needs a Name or an Id";
        const string Range = "ArgumentOutOfRangeException: a range must be finite and above 0 m (Parameter 'bed')\nActual value was 0.";
        Assert.Equal(["removed True", NullSpec, Unnamed, "removed True", "done", Range, "done", "done"], onTick.Select(a => a.ReplaceLineEndings("\n")));
        Assert.Equal(
        [
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Arsenals"), NullSpec,
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Arsenals"),
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Arsenals"),
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Ai.Set"), Range, "done",
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Ai.Reset"),
        ], onWorker.Select(a => a.ReplaceLineEndings("\n")));
        Assert.Equal(0, Volatile.Read(ref _writes));
        foreach (var api in new[] { "Arsenals.Define", "Arsenals.Extend", "Villager.SetRanges", "Villager.ResetRanges" })
            Assert.Single(kiln.FindLogs($"retired-arsenal: {api} was called after the mod unloaded, so it did nothing"));
    });

    // A call that one of the 33.23 checks refuses threw; it did not "do nothing", so it leaves no late line (the owner
    // key was resolved, and logged, before the member's checks ran). The first call that passes its checks logs the line.
    [Fact]
    public void A_retired_instances_call_that_a_check_refuses_leaves_no_late_line() => WithFakeTable((kiln, e) =>
    {
        var holder = TestMod("refused-holder");
        As(holder, () =>
        {
            Arsenals.Condition("refused:held", _ => true);
            Arsenals.Action("refused:held", _ => { });
            return 0;
        });
        var old = TestMod("retired-refused");
        var villager = new Villager(e, 7);
        var arsenal = Guid.Parse("5c1a7e00-0000-4000-8000-0000000a75e2");
        Func<string>[] onTick =
        [
            () => $"removed {Arsenals.Define("blades", null!).Removed}",
            () => $"removed {Arsenals.Extend(arsenal, null!).Removed}",
            () => { Arsenals.Condition("refused:held", _ => true); return "done"; },
            () => { Arsenals.Action("refused:held", _ => { }); return "done"; },
            () => { _ = CreatureVariants.Register(new CreatureVariant { Id = "", Base = "Enemy_Test_Base" }); return "done"; },
            () => { _ = CreatureVariants.AddSpawnRule(new CreatureSpawnRule("Enemy_Test_Base", "refused:none")); return "done"; },
        ];
        Func<string>[] onWorker =
        [
            () => $"removed {Arsenals.Define("blades", new ArsenalSpec()).Removed}",
            () => $"removed {Arsenals.Extend(arsenal, new ArsenalSpec()).Removed}",
            () => { villager.SetRanges(bed: 40); return "done"; },
            () => { villager.ResetRanges(); return "done"; },
        ];
        old.Retire();
        const string NullSpec = "ArgumentNullException: Value cannot be null. (Parameter 'spec')";
        Assert.Equal(
        [
            NullSpec, NullSpec,
            "InvalidOperationException: condition 'refused:held' is already registered by refused-holder",
            "InvalidOperationException: action 'refused:held' is already registered by refused-holder",
            "ArgumentException: a variant needs an id",
            "ArgumentException: spawn rule: unknown variant 'refused:none'",
        ], onTick.Select(c => RetiredInstance.Try(() => As(old, c))));
        Assert.Equal(
        [
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Arsenals"),
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Arsenals"),
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Ai.Set"),
            "InvalidOperationException: " + RetiredInstance.TickRefusal("Ai.Reset"),
        ], onWorker.Select(c => RetiredInstance.Try(() => RetiredInstance.OnWorker(old, c))));
        Assert.Empty(kiln.FindLogs("retired-refused: "));

        Assert.Equal("removed True", As(old, () => $"removed {Arsenals.Define("blades", new ArsenalSpec()).Removed}"));
        As(old, () =>
        {
            villager.SetRanges(bed: 40);
            Arsenals.Condition("refused:free", _ => true);
            return 0;
        });
        foreach (var api in new[] { "Arsenals.Define", "Villager.SetRanges", "Arsenals.Condition" })
            Assert.Single(kiln.FindLogs($"retired-refused: {api} was called after the mod unloaded, so it did nothing"));
        Assert.Equal(0, Volatile.Read(ref _writes));
        holder.Retire();
    });
}
