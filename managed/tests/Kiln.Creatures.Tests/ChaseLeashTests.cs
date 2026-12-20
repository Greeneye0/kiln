// SPDX-License-Identifier: MIT
// The chase leash (KILN_CF_LEASH, EnemySettings.maxTargetDistanceToHomeZone) as the managed side writes it: what reaches
// kiln.creatures' set, and every refusal said plainly: a creature without the component, an older core that does not know the
// field, a value that is no distance. What the native entry writes is native/services/creatures/tests/scaling_test.cpp.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]  // both put a table of their own in CreaturesNative
public sealed unsafe partial class ChaseLeashTests
{
    private static int _answer;
    private static readonly List<(uint Entity, uint Field, double Number)> Sets = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSet(ulong owner, uint e, uint field, uint index, CreaturesNative.Value* v)
    {
        if (_answer == CreaturesNative.Ok) Sets.Add((e, field, v->Number));
        return _answer;
    }

    private static void WithFakeSet(int answer, Action<KilnHarness, EntityId> run)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
        var table = (CreaturesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CreaturesNative.Table));
        ((uint*)table)[0] = (uint)sizeof(CreaturesNative.Table);
        ((uint*)table)[1] = 1;
        table->Set = &FakeSet;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        Sets.Clear();
        _answer = answer;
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

    private static CreatureRef Ref(EntityId e) => new(e, new Creatures.OwnerKey(7, null, "leash-test"));

    [Fact]
    public void A_leash_reaches_the_core_in_metres_and_0_is_no_limit() => WithFakeSet(CreaturesNative.Ok, (kiln, e) =>
    {
        kiln.Run(() => { Ref(e).SetLeash(25.5); Ref(e).SetLeash(0); });
        Assert.Equal([(e.Value, 14u, 25.5), (e.Value, 14u, 0.0)], Sets);
    });

    [Fact]
    public void An_older_core_is_named_as_the_reason_and_not_the_value() => WithFakeSet(CreaturesNative.InvalidArgument, (kiln, e) =>
    {
        var ex = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Ref(e).SetLeash(30)));
        Assert.Contains("a chase leash needs a newer kiln.creatures", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", ex.Message, StringComparison.Ordinal);
    });

    [Fact]
    public void A_creature_without_the_games_component_is_refused_with_the_reason() => WithFakeSet(CreaturesNative.Unavailable, (kiln, e) =>
    {
        var ex = Assert.Throws<NotSupportedException>(() => kiln.Run(() => Ref(e).SetLeash(30)));
        Assert.StartsWith($"entity {e}: no chase leash: it has no EnemySettings", ex.Message, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData(-1), InlineData(double.NaN), InlineData(double.PositiveInfinity)]
    public void What_is_no_distance_never_reaches_the_core(double metres) => WithFakeSet(CreaturesNative.Ok, (kiln, e) =>
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => kiln.Run(() => Ref(e).SetLeash(metres)));
        Assert.Empty(Sets);
    });
}
