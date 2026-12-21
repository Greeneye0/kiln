// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.BlockTests;

public sealed unsafe class CreatureRuleQueueTests
{
    // Fake the native lifetime-aware drain, including destruction/reuse by an earlier managed callback.
    private static readonly Queue<(uint Id, uint Entity, ulong Life)> Pending = [];
    private static readonly Dictionary<uint, ulong> Lives = [];
    private static uint _maxCapacity;
    private static int _dropped;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Drain(CreaturesNative.RuleWork* output, uint capacity)
    {
        _maxCapacity = Math.Max(_maxCapacity, capacity);
        uint n = 0;
        while (n < capacity && Pending.TryDequeue(out var work))
        {
            if (!Lives.TryGetValue(work.Entity, out var life) || life != work.Life)
            {
                _dropped++;
                continue;
            }
            output[n++] = new() { Kind = CreaturesNative.WorkAction, Entity = work.Entity, Id = work.Id };
        }
        return n;
    }

    // in this class: the test above installs a creatures table, and a timing switch with a table in place would call it
    [Fact]
    public void Timing_reads_back_what_was_last_set()
    {
        var before = Arsenals.Timing;
        try
        {
            Arsenals.Timing = true;
            Assert.True(Arsenals.Timing);
            Arsenals.Timing = false;
            Assert.False(Arsenals.Timing);
        }
        finally
        {
            Arsenals.Timing = before;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Actions_validate_lifetimes_after_each_callback(bool replace)
    {
        var handle = new ArsenalHandle(Guid.NewGuid(), Creatures.OwnerKey.Named("queue-test"), "queue-test");
        var ran = new List<uint>();
        var first = Act.Custom(npc =>
        {
            ran.Add(1);
            if (replace) Lives[2]++;  // DestroyEntity(2), followed by a new entity at exactly the same ID/address.
        });
        var second = Act.Custom(npc => ran.Add(2));
        var third = Act.Custom(npc => ran.Add(3));
        var firstId = RulePump.Bind(first, handle)["id"]!.GetValue<uint>();
        var secondId = RulePump.Bind(second, handle)["id"]!.GetValue<uint>();
        var thirdId = RulePump.Bind(third, handle)["id"]!.GetValue<uint>();
        Lives.Clear();
        Lives[1] = Lives[2] = Lives[3] = 1;
        Pending.Clear();
        Pending.Enqueue((firstId, 1, 1));
        Pending.Enqueue((secondId, 2, 1));
        Pending.Enqueue((thirdId, 3, 1));
        _maxCapacity = 0;
        _dropped = 0;
        var table = new CreaturesNative.Table { RulesDrain = &Drain };
        *(uint*)&table = (uint)sizeof(CreaturesNative.Table);
        var field = typeof(CreaturesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        try
        {
            field.SetValue(null, Pointer.Box(&table, typeof(CreaturesNative.Table*)));
            RulePump.Pump();
            Assert.Equal(replace ? new uint[] { 1, 3 } : [1, 2, 3], ran);
            Assert.Equal(replace ? 1 : 0, _dropped);
            Assert.Equal(1u, _maxCapacity);
            Assert.Equal(replace ? 0 : 1, RulePump.RunsOf(second));
            Assert.Empty(Pending);
        }
        finally
        {
            RulePump.Release(handle);
            field.SetValue(null, previous);
        }
    }

    // ---- conditions: as many as mods make ----

    private static readonly Queue<(uint Slot, uint Entity)> Reads = [];
    private static readonly List<string> Values = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint DrainReads(CreaturesNative.RuleWork* output, uint capacity)
    {
        if (!Reads.TryDequeue(out var r)) return 0;
        output[0] = new() { Kind = CreaturesNative.WorkCondition, Entity = r.Entity, Id = r.Slot };
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetCondition(uint e, uint slot, uint value)
    {
        Values.Add($"{e} {slot} {value}");
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearCondition(uint slot)
    {
        Values.Add($"clear {slot}");
        return CreaturesNative.Ok;
    }

    // A freed place is only forgotten natively on the tick thread; what ran before in this process must not decide that.
    private sealed class OnTheTickThread : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private static void WithConditions(Action run)
    {
        Reads.Clear();
        Values.Clear();
        var table = new CreaturesNative.Table
        {
            RulesDrain = &DrainReads, RulesConditionSet = &SetCondition, RulesConditionClear = &ClearCondition, RulesPump = &PumpFlags,
        };
        *(uint*)&table = (uint)sizeof(CreaturesNative.Table);
        var field = typeof(CreaturesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
        var (previous, backend) = (field.GetValue(null), Backend.Current);
        try
        {
            field.SetValue(null, Pointer.Box(&table, typeof(CreaturesNative.Table*)));
            Backend.Current = new OnTheTickThread();
            run();
        }
        finally
        {
            Backend.Current = backend;
            field.SetValue(null, previous);
        }
    }

    private static ArsenalHandle Handle() => new(Guid.NewGuid(), Creatures.OwnerKey.Named("condition-test"), "condition-test");

    [Fact]
    public void Every_custom_condition_gets_its_own_answer() => WithConditions(() =>
    {
        var handle = Handle();
        var asked = new List<int>();
        var slots = new List<uint>();
        for (var i = 0; i < 400; i++)
        {
            var n = i;
            slots.Add((uint)RulePump.Bind(Is.Custom(_ => { asked.Add(n); return n % 3 == 0; }, 60), handle)["slot"]!.GetValue<int>());
        }
        Assert.Equal(400, slots.Distinct().Count());
        Values.Clear();  // places an earlier test freed are forgotten when they are taken again
        foreach (var n in new[] { 0, 255, 256, 399 }) Reads.Enqueue((slots[n], 7));
        Reads.Enqueue((999_999, 7));  // no such condition
        RulePump.Pump();
        Assert.Equal([0, 255, 256, 399], asked.Order());
        Assert.Equal([$"7 {slots[0]} 1", $"7 {slots[255]} 1", $"7 {slots[256]} 0", $"7 {slots[399]} 1"], Values.OrderBy(v => slots.IndexOf(uint.Parse(v.Split(' ')[1]))));
        Values.Clear();
        RulePump.Release(handle);
        Assert.Equal(400, Values.Count(v => v.StartsWith("clear ", StringComparison.Ordinal)));
        var again = Handle();
        Assert.Contains((uint)RulePump.Bind(Is.Custom(_ => true), again)["slot"]!.GetValue<int>(), slots);  // a freed place is taken again
        RulePump.Release(again);
    });

    [Fact]
    public void A_condition_in_a_freed_place_is_forgotten_there_first() => WithConditions(() =>
    {
        var old = Handle();
        var slot = RulePump.Bind(Is.Custom(_ => true), old)["slot"]!.GetValue<int>();
        RulePump.Release(old);
        Reads.Enqueue(((uint)slot, 7));  // the creature's old rules read it once more: the native side marks it as asked
        RulePump.Pump();
        Values.Clear();
        var next = Handle();
        Assert.Equal(slot, RulePump.Bind(Is.Custom(_ => true), next)["slot"]!.GetValue<int>());
        Assert.Equal([$"clear {slot}"], Values);  // else the creature would never ask for the new one
        RulePump.Release(next);
    });

    [Fact]
    public void A_condition_may_make_more_conditions() => WithConditions(() =>
    {
        var (first, second) = (Handle(), Handle());
        var made = new List<int>();
        var slot = RulePump.Bind(Is.Custom(_ =>
        {
            for (var i = 0; i < 300; i++)
            {
                var n = i;  // a lambda that captures nothing is one and the same condition each time
                made.Add(RulePump.Bind(Is.Custom(_ => n >= 0), second)["slot"]!.GetValue<int>());
            }
            return true;
        }, 60), first)["slot"]!.GetValue<int>();
        Reads.Enqueue(((uint)slot, 7));
        RulePump.Pump();
        Assert.Contains($"7 {slot} 1", Values);
        Assert.Equal(300, made.Distinct().Count());
        Reads.Enqueue(((uint)made[^1], 7));
        RulePump.Pump();
        Assert.Contains($"7 {made[^1]} 1", Values);
        RulePump.Release(first);
        RulePump.Release(second);
    });

    [Fact]
    public void A_mods_conditions_go_with_it_and_another_mods_stay() => WithConditions(() =>
    {
        static ModContext Mod(string id) => HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", "no-such-folder"), 0, "no-such-folder");
        var (mine, theirs) = (Mod("mine"), Mod("theirs"));
        RulePump.BindCondition("mine:a", _ => true, 60, mine);
        RulePump.BindCondition("theirs:a", _ => true, 60, theirs);
        RulePump.BindCondition("mine:b", _ => true, 60, mine);
        var handle = Handle();
        var kept = RulePump.Bind(Is.Named("theirs:a"), handle)["slot"]!.GetValue<int>();
        Values.Clear();
        RulePump.Retire(mine);
        Assert.Equal(2, Values.Count(v => v.StartsWith("clear ", StringComparison.Ordinal)));
        Reads.Enqueue(((uint)kept, 7));
        RulePump.Pump();
        Assert.Contains($"7 {kept} 1", Values);
        RulePump.Release(handle);
        RulePump.Retire(theirs);
    });

    // ---- attack picks: the native side asks once per creature and waits for an override (rules.cpp pick_asked) ----

    private static readonly Queue<uint> Asks = [];
    private static readonly List<string> Overrides = [];
    private static Guid? _arsenal;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint DrainPick(CreaturesNative.RuleWork* output, uint capacity)
    {
        if (!Asks.TryDequeue(out var e)) return 0;
        output[0] = new() { Kind = CreaturesNative.WorkPick, Entity = e };
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ArsenalOf(uint e, CreaturesNative.GuidBytes* g, uint* known)
    {
        if (_arsenal is not { } a) return CreaturesNative.NotFound;
        *g = CreaturesNative.GuidBytes.From(a);
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Override(ulong owner, uint e, CreaturesNative.AttackOverride* o)
    {
        Overrides.Add($"{e} {(owner == 0 ? "no owner" : o == null ? "clear" : "set")}");
        return CreaturesNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Define(ulong owner, NativeStr json, byte* error, nuint cap, nuint* len) => CreaturesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RemoveArsenal(ulong owner, CreaturesNative.GuidBytes* g) => CreaturesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PickArsenal(ulong owner, CreaturesNative.GuidBytes* g, uint on) => CreaturesNative.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PumpFlags(uint flags)
    {
    }

    private static void WithPicks(Action run)
    {
        Asks.Clear();
        Overrides.Clear();
        _arsenal = null;
        var table = new CreaturesNative.Table
        {
            RulesDrain = &DrainPick, ArsenalOf = &ArsenalOf, SetAttackOverride = &Override, ArsenalDefine = &Define, ArsenalRemove = &RemoveArsenal,
            AttackPickArsenal = &PickArsenal, RulesPump = &PumpFlags,
        };
        *(uint*)&table = (uint)sizeof(CreaturesNative.Table);
        var field = typeof(CreaturesNative).GetField("_t", BindingFlags.Static | BindingFlags.NonPublic)!;
        var (previous, backend) = (field.GetValue(null), Backend.Current);
        try
        {
            field.SetValue(null, Pointer.Box(&table, typeof(CreaturesNative.Table*)));
            Backend.Current = new OnTheTickThread();  // Arsenals is the tick's: a test kit's harness that ran before must not decide that
            run();
        }
        finally
        {
            Backend.Current = backend;
            field.SetValue(null, previous);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pick_nobody_answers_is_asked_again(bool readable) => WithPicks(() =>
    {
        _arsenal = readable ? Guid.NewGuid() : null;  // an arsenal no picker is on now (his order changed it since), or none to read
        Asks.Enqueue(41);
        RulePump.Pump();
        // without an override or its clear he would wait for this answer, and start no attack, for good
        Assert.Equal(["41 clear"], Overrides);
    });

    [Fact]
    public void An_arsenal_defined_again_asks_its_new_picker() => WithPicks(() =>
    {
        var id = Guid.NewGuid();
        var owner = Creatures.OwnerKey.Named("pick-test");
        var asked = new List<string>();
        ArsenalSpec Spec(string name) => new() { PickAttack = _ => { asked.Add(name); return null; }, PickEvery = 60 };
        Arsenals.DefineFor(id, Spec("old"), owner, "pick-test", "pick-test");
        _arsenal = id;
        Asks.Enqueue(42);
        RulePump.Pump();
        Assert.Equal(["old"], asked);
        Assert.Equal(["42 set"], Overrides);
        Overrides.Clear();
        Arsenals.DefineFor(id, Spec("new"), owner, "pick-test", "pick-test");
        Assert.Equal(["42 clear"], Overrides);  // the old picker's answer goes, so the creature asks again
        Asks.Enqueue(42);
        RulePump.Pump();
        Assert.Equal(["old", "new"], asked);
        Assert.Equal(1, Arsenals.RemoveOwned(owner, null));
        Assert.Equal("42 clear", Overrides[^1]);
    });
}
