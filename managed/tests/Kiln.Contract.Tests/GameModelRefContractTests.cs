// SPDX-License-Identifier: MIT
// GameModelRef (33.x, api-geometry): the typed model reference appearance and scene build on. The native mirror's layout is
// checked by native/services/visuals/tests/model_ref_abi_test.c; these tests pin the managed contract.
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class GameModelRefContractTests
{
    [Fact]
    public void GameModelRef_DefaultIsNoneAndNamed()
    {
        var none = default(GameModelRef);
        Assert.True(none.IsNone);
        Assert.Equal(GameModelRefKind.None, none.Kind);
        Assert.False(none.IsPortable);
        Assert.Equal("none", none.Key);
        Assert.Equal("No model", none.DisplayName);
        Assert.Equal(GameModelRef.None, none);
        Assert.True(none.ItemId.IsNone);
        Assert.Null(none.PropKey);
    }

    [Fact]
    public void GameModelRef_ItemIsPortableWithStableKey()
    {
        var r = GameModelRef.Item(new ItemId(0x1234abcd));
        Assert.Equal(GameModelRefKind.Item, r.Kind);
        Assert.True(r.IsPortable);
        Assert.Equal(new ItemId(0x1234abcd), r.ItemId);
        Assert.Null(r.PropKey);
        Assert.Equal("item:0x1234abcd", r.Key);
        Assert.Equal(r.Key, r.ToString());
        Assert.False(string.IsNullOrWhiteSpace(r.DisplayName));
        Assert.True(GameModelRef.TryParse(r.Key, out var back));
        Assert.Equal(r, back);
        Assert.True(GameModelRef.TryParse("item:305441741", out var dec));
        Assert.Equal(r, dec);
        Assert.Throws<ArgumentException>(() => GameModelRef.Item(ItemId.None));
    }

    [Fact]
    public void GameModelRef_PropKeyIsExactAndChecked()
    {
        var r = GameModelRef.Prop("Prop_Lantern_01");
        Assert.Equal(GameModelRefKind.Prop, r.Kind);
        Assert.True(r.IsPortable);
        Assert.Equal("Prop_Lantern_01", r.PropKey);
        Assert.Equal("prop:Prop_Lantern_01", r.Key);
        Assert.Equal("Lantern", r.DisplayName);
        Assert.NotEqual(r, GameModelRef.Prop("prop_lantern_01"));
        Assert.True(GameModelRef.TryParse(r.Key, out var back));
        Assert.Equal(r, back);
        Assert.Equal(r.GetHashCode(), back.GetHashCode());

        Assert.Throws<ArgumentException>(() => GameModelRef.Prop(""));
        Assert.Throws<ArgumentException>(() => GameModelRef.Prop(null!));
        Assert.Throws<ArgumentException>(() => GameModelRef.Prop(" Prop_A"));
        Assert.Throws<ArgumentException>(() => GameModelRef.Prop("Prop\nA"));
        Assert.Throws<ArgumentException>(() => GameModelRef.Prop(new string('x', GameModelRef.MaxPropKeyBytes + 1)));
        _ = GameModelRef.Prop(new string('x', GameModelRef.MaxPropKeyBytes));
        // multi-byte UTF-8 counts bytes, not characters
        Assert.Throws<ArgumentException>(() => GameModelRef.Prop(new string('é', 64)));
    }

    [Fact]
    public void GameModelRef_ModelIsPortableByItsGuid()
    {
        var id = new Guid("c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e11");
        var r = GameModelRef.Model(id);
        Assert.Equal(GameModelRefKind.Model, r.Kind);
        Assert.True(r.IsPortable);
        Assert.False(r.IsNone);
        Assert.Equal(id, r.ModelId);
        Assert.True(r.ItemId.IsNone);
        Assert.Null(r.PropKey);
        Assert.Equal("model:c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e11", r.Key);
        Assert.Equal("Model c6e8e512", r.DisplayName);
        Assert.True(GameModelRef.TryParse(r.Key, out var back));
        Assert.Equal(r, back);
        Assert.Equal(r.GetHashCode(), back.GetHashCode());
        Assert.NotEqual(r, GameModelRef.Model(Guid.Parse("c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e12")));
        Assert.Equal(Guid.Empty, GameModelRef.Prop("Prop_A").ModelId);
        Assert.Throws<ArgumentException>(() => GameModelRef.Model(Guid.Empty));
        foreach (var bad in new[] { "model:", "model:00000000-0000-0000-0000-000000000000", "model:c6e8e5120b1a4f6e9d2a9b3a2d1c0e11",
                     "model:{c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e11}", "model:c6e8e512-0b1a-4f6e-9d2a-9b3a2d1c0e11 " })
            Assert.False(GameModelRef.TryParse(bad, out _), bad);
    }

    [Fact]
    public void GameModelRef_RejectsLossyOrUnstampedIdentities()
    {
        Assert.False(GameModelRef.TryParse("item:1\0", out _));
        Assert.False(GameModelRef.TryParse("prop:\ud800", out _));
        Assert.Throws<ArgumentException>(() => GameModelRef.Prop("\udfff"));
        var child = new EntityId(4321);
        Assert.Throws<ArgumentException>(() => GameModelRef.Live(new EntityRef(child, 1), 0, false, null));
        Assert.Throws<ArgumentException>(() => GameModelRef.Live(new EntityRef(child, 1UL << 32), 1, false, null));
        Assert.Equal("prop:🌱", GameModelRef.Prop("🌱").Key);
    }

    [Fact]
    public void GameModelRef_TryParseRefusesEverythingElse()
    {
        foreach (var bad in new[] { null, "", "live", "item:", "item:0", "item:0x", "item:0x123456789", "item:-1",
                     "item:abc", "prop:", "prop: x", "PROP:x", "template:x", "item:0x0" })
        {
            Assert.False(GameModelRef.TryParse(bad, out var v), bad ?? "(null)");
            Assert.True(v.IsNone);
        }
        Assert.True(GameModelRef.TryParse("none", out var none));
        Assert.True(none.IsNone);
    }

    [Fact]
    public void GameModelRef_LiveIsInternalUnforgeableAndNotPortable()
    {
        var child = new EntityRef(new EntityId(4321), 77);
        var live = GameModelRef.Live(child, session: 9, clientWorld: false, "Lantern");
        Assert.Equal(GameModelRefKind.LiveVisual, live.Kind);
        Assert.False(live.IsPortable);
        Assert.Equal("live", live.Key);
        Assert.Equal("Lantern", live.DisplayName);
        Assert.Equal(child, live.Instance);
        Assert.Equal(9ul, live.Session);
        Assert.Equal(0u, live.WorldKind);
        Assert.False(GameModelRef.TryParse(live.Key, out _));
        // the same id with another incarnation or session is another reference
        Assert.NotEqual(live, GameModelRef.Live(new EntityRef(new EntityId(4321), 78), 9, false, "Lantern"));
        Assert.NotEqual(live, GameModelRef.Live(child, 10, false, "Lantern"));
        Assert.NotEqual(live, GameModelRef.Live(child, 9, true, "Lantern"));
        Assert.Equal(2u, GameModelRef.Live(child, 9, true, null).WorldKind);
        // the display name does not make it another reference, and an unnamed one still has a name
        Assert.Equal(live, GameModelRef.Live(child, 9, false, "Other"));
        Assert.Equal("Live visual", GameModelRef.Live(child, 9, false, null).DisplayName);
        // no incarnation: refused
        Assert.Throws<ArgumentException>(() => GameModelRef.Live(new EntityRef(new EntityId(4321), 0), 9, false, null));
        Assert.Throws<ArgumentException>(() => GameModelRef.Live(EntityRef.None, 9, false, null));
        // portable references expose no instance
        Assert.True(GameModelRef.Prop("Prop_A").Instance.IsNone);
        // no public way to make one: no public constructor besides default, no public factory with an entity
        var t = typeof(GameModelRef);
        Assert.DoesNotContain(t.GetConstructors(), c => c.GetParameters().Length > 0);
        Assert.DoesNotContain(t.GetMethods(), m => m.IsPublic && m.GetParameters().Any(p => p.ParameterType == typeof(EntityRef) || p.ParameterType == typeof(EntityId)));
    }

    [Fact]
    public void GameModelRef_KindsHaveDisplayNames()
    {
        foreach (GameModelRefKind k in Enum.GetValues<GameModelRefKind>())
            Assert.False(string.IsNullOrWhiteSpace(GameModelRefKinds.DisplayName(k)));
        Assert.Equal("Unknown model reference", GameModelRefKinds.DisplayName((GameModelRefKind)99));
        // numbers are the native kinds (kiln_model_ref.h KILN_MODEL_REF_*)
        Assert.Equal(0, (int)GameModelRefKind.None);
        Assert.Equal(1, (int)GameModelRefKind.Item);
        Assert.Equal(2, (int)GameModelRefKind.Prop);
        Assert.Equal(3, (int)GameModelRefKind.LiveVisual);
        Assert.Equal(5, (int)GameModelRefKind.Model);
    }

    [Fact]
    public void GameModelRef_KindsDoNotCompareEqual()
    {
        var item = GameModelRef.Item(new ItemId(5));
        var prop = GameModelRef.Prop("Prop_5");
        Assert.NotEqual(item, prop);
        Assert.True(item != prop);
        Assert.False(item == prop);
        Assert.False(item.Equals((object)"item:0x00000005"));
    }
}
