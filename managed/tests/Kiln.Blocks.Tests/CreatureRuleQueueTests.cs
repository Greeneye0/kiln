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
        var previous = field.GetValue(null);
        try
        {
            field.SetValue(null, Pointer.Box(&table, typeof(CreaturesNative.Table*)));
            run();
        }
        finally { field.SetValue(null, previous); }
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
