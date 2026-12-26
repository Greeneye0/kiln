// SPDX-License-Identifier: MIT
// CreatureRef.TopSpeed (KILN_CF_TOP_SPEED) as the managed side asks for it: what reaches kiln.creatures' set, get and
// reset, null for "no mod set one" both ways, and every refusal said plainly. What the native entries write is
// native/services/creatures/tests/scaling_test.cpp and top_speed_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]  // both put a table of their own in CreaturesNative
public sealed unsafe class TopSpeedTests
{
    private const uint Field = 15;
    private static int _answer;
    private static int? _readAnswer;  // the read's own answer; null: the same as every other call's
    private static double _reads;
    private static readonly List<string> Calls = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSet(ulong owner, uint e, uint field, uint index, CreaturesNative.Value* v)
    {
        if (_answer == CreaturesNative.Ok) Calls.Add($"set {owner} {field} {v->Number}");
        return _answer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(uint e, uint field, uint index, CreaturesNative.Value* v)
    {
        v->Number = _reads;
        return field == Field ? _readAnswer ?? _answer : CreaturesNative.InvalidArgument;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeReset(ulong owner, uint e, uint field, uint index, uint* n)
    {
        Calls.Add($"reset {owner} {field}");
        *n = 1;
        return _answer;
    }

    private static void With(int answer, double reads, Action<KilnHarness, EntityId> run)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
        var table = (CreaturesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CreaturesNative.Table));
        ((uint*)table)[0] = (uint)sizeof(CreaturesNative.Table);
        ((uint*)table)[1] = 1;
        table->Set = &FakeSet;
        table->Get = &FakeGet;
        table->Reset = &FakeReset;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        Calls.Clear();
        _answer = answer;
        _readAnswer = null;
        _reads = reads;
        try
        {
            Swap(typeof(CreaturesNative), "_t", Pointer.Box(table, typeof(CreaturesNative.Table*)));
            Swap(typeof(Creatures), "_listening", 1);
            run(kiln, e);
        }
        finally
        {
            for (var i = restore.Count - 1; i >= 0; i--) restore[i].Field.SetValue(null, restore[i].Was);
            NativeMemory.Free(table);
        }
    }

    private static CreatureRef Ref(EntityId e) => new(e, new Creatures.OwnerKey(7, null, "top-speed-test"));

    [Fact]
    public void A_top_speed_is_set_in_metres_a_second_and_null_takes_the_mods_own_back() => With(CreaturesNative.Ok, 0, (kiln, e) =>
    {
        kiln.Run(() =>
        {
            var creature = Ref(e);
            creature.TopSpeed = 12.5f;
            creature.TopSpeed = 0;
            creature.TopSpeed = null;
        });
        Assert.Equal(["set 7 15 12.5", "set 7 15 0", "reset 7 15"], Calls);
    });

    [Theory]
    [InlineData(12.5, 12.5f)]
    [InlineData(0.0, 0f)]
    [InlineData(-1.0, null)]
    public void The_read_is_the_speed_that_counts_and_null_without_one(double native, float? expected) =>
        With(CreaturesNative.Ok, native, (kiln, e) =>
        {
            float? got = null;
            kiln.Run(() => got = Ref(e).TopSpeed);
            Assert.Equal(expected, got);
        });

    [Theory]
    [InlineData(-0.5f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void No_speed_is_refused_before_it_is_asked(float speed) => With(CreaturesNative.Ok, 0, (kiln, e) =>
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => kiln.Run(() => Ref(e).TopSpeed = speed));
        Assert.Empty(Calls);
    });

    [Fact]
    public void An_older_core_is_named_as_the_reason() => With(CreaturesNative.InvalidArgument, 0, (kiln, e) =>
    {
        var set = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Ref(e).TopSpeed = 9));
        var read = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => _ = Ref(e).TopSpeed));
        foreach (var message in new[] { set.Message, read.Message })
            Assert.Contains("a top speed needs a newer kiln.creatures", message, StringComparison.Ordinal);
    });

    [Fact]
    public void A_speed_its_factor_makes_no_number_is_not_blamed_on_an_older_core() => With(CreaturesNative.InvalidArgument, -1, (kiln, e) =>
    {
        _readAnswer = CreaturesNative.Ok;
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => kiln.Run(() => Ref(e).TopSpeed = 3e38f));
        Assert.Contains("speed factor", ex.Message, StringComparison.Ordinal);
    });

    [Fact]
    public void A_creature_without_speeds_is_refused_with_the_reason() => With(CreaturesNative.Unavailable, 0, (kiln, e) =>
    {
        var ex = Assert.Throws<NotSupportedException>(() => kiln.Run(() => Ref(e).TopSpeed = 9));
        Assert.StartsWith($"entity {e}: no top speed:", ex.Message, StringComparison.Ordinal);
    });
}
