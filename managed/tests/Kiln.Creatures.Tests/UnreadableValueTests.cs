// SPDX-License-Identifier: MIT
// A value read on an entity that exists but lacks it ("read unavailable", e.g. Faction on a part or a prop) names the
// value and what the entity is, so a mod and a report can tell it from a creature. Other answers keep their exceptions.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("UnreadableValue")]
public sealed unsafe class UnreadableValueTests
{
    private static int _answer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGet(uint e, uint field, uint index, CreaturesNative.Value* v)
    {
        if (_answer != CreaturesNative.Ok) return _answer;
        v->Number = 5;
        return CreaturesNative.Ok;
    }

    private static void WithFakeGet(int answer, Action<KilnHarness> run)
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        kiln.Step(1);
        var table = (CreaturesNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CreaturesNative.Table));
        ((uint*)table)[0] = (uint)sizeof(CreaturesNative.Table);
        ((uint*)table)[1] = 1;
        table->Get = &FakeGet;
        var restore = new List<(FieldInfo Field, object? Was)>();
        void Swap(Type type, string field, object? value)
        {
            var f = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, field);
            restore.Add((f, f.GetValue(null)));
            f.SetValue(null, value);
        }
        _answer = answer;
        try
        {
            Swap(typeof(CreaturesNative), "_t", Pointer.Box(table, typeof(CreaturesNative.Table*)));
            Swap(typeof(Creatures), "_listening", 1);
            run(kiln);
        }
        finally
        {
            for (var i = restore.Count - 1; i >= 0; i--) restore[i].Field.SetValue(null, restore[i].Was);
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void Faction_on_an_entity_without_one_names_the_value_and_its_template()
    {
        WithFakeGet(CreaturesNative.Unavailable, kiln =>
        {
            var template = kiln.Spawned.AddTemplate("Prop_Test_Antler", TemplateKind.Prop, "Antler");
            var spawned = kiln.Run(() => Spawn.Entity(template, new WorldPosition(10, 0, 10)));
            kiln.Step();
            var e = spawned.Result;
            var ex = Assert.Throws<NotSupportedException>(() => kiln.Run(() => Creatures.Of(e).Faction));
            Assert.Equal($"entity {e} (Prop_Test_Antler): read Faction: {CreaturesNative.Describe(CreaturesNative.Unavailable)}", ex.Message);

            var bare = kiln.Entities.Create(new WorldPosition(20, 0, 20));
            ex = Assert.Throws<NotSupportedException>(() => kiln.Run(() => Creatures.Of(bare).SpeedFactor));
            Assert.StartsWith($"entity {bare} (no template): read SpeedFactor: unavailable", ex.Message);
            ex = Assert.Throws<NotSupportedException>(() => kiln.Run(() => Creatures.Of(bare).Resistance[DamageKind.Cut]));
            Assert.StartsWith($"entity {bare} (no template): read Resistance[Cut]: unavailable", ex.Message);
            Assert.DoesNotContain('\n', ex.Message);
        });
    }

    [Fact]
    public void A_read_that_works_or_a_missing_entity_is_unchanged()
    {
        WithFakeGet(CreaturesNative.Ok, kiln =>
        {
            var e = kiln.Entities.Create(new WorldPosition(10, 0, 10));
            Assert.Equal(5, kiln.Run(() => Creatures.Of(e).Level));  // Faction's byte goes through the game's enum, absent here
        });
        WithFakeGet(CreaturesNative.NotFound, kiln =>
        {
            var e = new EntityId(4242);
            var ex = Assert.Throws<KeyNotFoundException>(() => kiln.Run(() => Creatures.Of(e).Faction));
            Assert.Equal($"entity {e}: read: {CreaturesNative.Describe(CreaturesNative.NotFound)}", ex.Message);
        });
    }

    [Fact]
    public void Every_value_field_has_its_public_name()
    {
        for (var f = CreaturesNative.Level; f <= CreaturesNative.Leash; f++)
            Assert.DoesNotContain("field", CreatureRef.FieldName(f), StringComparison.Ordinal);
        Assert.Equal("field 99", CreatureRef.FieldName(99));
    }
}
