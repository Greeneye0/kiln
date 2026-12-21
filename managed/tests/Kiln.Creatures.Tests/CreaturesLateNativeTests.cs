// SPDX-License-Identifier: MIT
// Late calls into Kiln.Creatures members that write straight to kiln.creatures (Kiln 1.0, the late-call plan's R3), over a
// fake table that counts the writes: CreatureRef.SetPhase, its Features.Reset and Resistance.Reset, Arsenals.JobHandler and
// Is.Job/Act.Job. A late call is code of a mod that already unloaded (its thread, a timer, an await): it writes nothing and
// throws nothing new.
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
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        _phases = _jobs = _resets = 0;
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
        LateCalls.LateCall(old, () => kept.SetPhase("late-phase:angry"), () => Volatile.Read(ref _phases), refused: static _ => false);
        LateCalls.LateCall(old, () => Creatures.Of(e).SetPhase("late-phase:angry"), () => Volatile.Read(ref _phases), refused: static _ => false);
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
        LateCalls.LateCall(old, () => kept.Features.Reset(), () => Volatile.Read(ref _resets), refused: static _ => false);
        LateCalls.LateCall(old, () => kept.Resistance.Reset(DamageKind.Physical), () => Volatile.Read(ref _resets), refused: static _ => false);
        LateCalls.LateCall(old, () => Creatures.Of(e).Features.Reset(), () => Volatile.Read(ref _resets), refused: static _ => false);
        LateCalls.LateCall(old, () => Creatures.Of(e).Resistance.Reset(DamageKind.Physical), () => Volatile.Read(ref _resets), refused: static _ => false);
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
        LateCalls.LateCall(old, () => Arsenals.JobHandler(7, 1), () => Volatile.Read(ref _jobs), refused: _ => false);
        static bool Kept(Exception e) => LateCalls.IsKeptRefusal(e) && !e.Message.Contains("must be called from a mod", StringComparison.Ordinal);
        LateCalls.LateCall(old, () => _ = Is.Job(7), refused: Kept);
        LateCalls.LateCall(old, () => _ = Act.Job(7), refused: Kept);
        Assert.Equal(0, _jobs);
        var next = TestMod("late-job");
        As(next, () => { Arsenals.JobHandler(7, 1); return 0; });
        Assert.Equal(1, _jobs);
        next.Retire();
    });
}
