// SPDX-License-Identifier: MIT
// What a hit's sound and sparks go by (since 0.2.0-dev.33.28): the two materials of the hit's record, on the events
// kiln.combat already reports, readable and, on a hit that has not applied yet, writable. The numbers and words are the
// game's own (tools/kfc hit-materials); native/services/combat/tests/reflected_test.cpp covers the record itself.
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CombatHitMaterialTests : FakeTableTest
{
    private const uint Blade = 0x1bfcab66, Plate = 0x8c53e584, Flesh = 0x66bd5f4d, PlayerLeather = 0x0f59e727,
        Nobodys = 0x12345678;

    private static nint _listener;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeSetListener(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
    {
        _listener = (nint)fn;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeStatus(CombatNative.Status* s)
    {
        s->Health = s->Hits = 1;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeRelease(ulong owner) => 0;

    public CombatHitMaterialTests()
    {
        _listener = 0;
        var t = Alloc<CombatNative.TableV3>();
        t->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(CombatNative.TableV3), Version = 1 };
        t->V2.V1.SetListener = &FakeSetListener;
        t->V2.V1.GetStatus = &FakeStatus;
        t->V2.V1.ReleaseOwner = &FakeRelease;
        Swap(typeof(Combat), "_listening", 0);
        Serve("kiln.combat", (CombatNative.Table*)t, typeof(CombatNative), "_t");
    }

    public override void Dispose()
    {
        Mod.Retire();
        base.Dispose();
    }

    private static CombatNative.Event Hit(uint kind, uint source, uint target, ulong id = 1) => new()
    {
        Size = (uint)sizeof(CombatNative.Event),
        Kind = kind,
        Id = id,
        Target = 300,
        Part = 300,
        Attacker = 1,
        Source = 2,
        Amount = 10,
        HealthBefore = 100,
        HealthMax = 100,
        MaterialA = source,
        MaterialB = target,
    };

    private void Deliver(CombatNative.Event[] events)
    {
        Assert.True(Combat.EnsureListener());
        fixed (CombatNative.Event* p = events)
            ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(p, (uint)events.Length, null);
    }

    [Fact]
    public void A_hit_says_what_hit_and_what_was_hit()
    {
        var hurt = new List<EntityHurtEvent>();
        var damaged = new List<EntityDamagedEvent>();
        using var a = Events.On<EntityHurtEvent>(hurt.Add);
        using var b = Events.On<EntityDamagedEvent>(damaged.Add);
        Deliver([Hit(CombatNative.Hurt, Blade, Plate), Hit(CombatNative.Damaged, Blade, Flesh, 2)]);

        var h = Assert.Single(hurt);
        Assert.Equal(Plate, h.TargetMaterial!.Value.Id);
        Assert.Equal("armor_plate", h.TargetMaterial.Value.Word);
        Assert.Equal("Plate armour", h.TargetMaterial.Value.DisplayName);
        Assert.True(h.TargetMaterial.Value.IsArmour);
        Assert.Equal("weapon_blade", h.SourceMaterial!.Value.Word);
        Assert.False(h.SourceMaterial.Value.IsArmour);

        var d = Assert.Single(damaged);
        Assert.Equal("armor_flesh", d.TargetMaterial!.Value.Word);
        Assert.Equal("Flesh", d.TargetMaterial.Value.DisplayName);
        Assert.False(d.TargetMaterial.Value.IsArmour);
        Assert.Equal(Blade, d.SourceMaterial!.Value.Id);
    }

    [Fact]
    public void Nothing_known_is_null_and_a_material_without_a_word_still_reads_as_one()
    {
        var hurt = new List<EntityHurtEvent>();
        using var a = Events.On<EntityHurtEvent>(hurt.Add);
        Deliver([Hit(CombatNative.Hurt, 0, 0), Hit(CombatNative.Hurt, 0, Nobodys, 2)]);

        Assert.Null(hurt[0].TargetMaterial);
        Assert.Null(hurt[0].SourceMaterial);
        var m = hurt[1].TargetMaterial!.Value;
        Assert.Equal((Nobodys, "", "Material 0x12345678"), (m.Id, m.Word, m.DisplayName));
        Assert.Null(m.IsArmour);
    }

    [Fact]
    public void A_handler_changes_what_the_sparks_and_sound_go_by_before_the_hit_applies()
    {
        var events = new[]
        {
            Hit(CombatNative.Hurt, Blade, Flesh, 1),
            Hit(CombatNative.Hurt, Blade, Flesh, 2),
            Hit(CombatNative.Hurt, Nobodys, Flesh, 3),
            Hit(CombatNative.Heal, Blade, Flesh, 4),
        };
        using var a = Events.On<EntityHurtEvent>(e =>
        {
            if (e.Step == 0 && e.TargetMaterial is { IsArmour: false })
            {
                e.TargetMaterial = HitMaterial.PlateArmour;
                Assert.Equal("armor_plate", e.TargetMaterial.Value.Word);  // read back
            }
        });
        using var b = Events.On<EntityHealEvent>(e => { e.TargetMaterial = null; e.SourceMaterial = HitMaterial.Of("armor_leather"); });
        events[1].Step = events[2].Step = 1;
        Deliver(events);
        Assert.True(Combat.EnsureListener());
        var after = new CombatNative.Event[events.Length];
        fixed (CombatNative.Event* p = events)
        {
            ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(p, (uint)events.Length, null);
            for (var i = 0; i < after.Length; i++) after[i] = p[i];
        }
        Assert.Equal((Blade, Plate), (after[0].MaterialA, after[0].MaterialB));
        Assert.Equal((Blade, Flesh), (after[1].MaterialA, after[1].MaterialB));  // nobody touched it
        Assert.Equal((Nobodys, Flesh), (after[2].MaterialA, after[2].MaterialB));  // a number without a word stays
        Assert.Equal((HitMaterial.Of("armor_leather").Id, 0u), (after[3].MaterialA, after[3].MaterialB));
    }

    [Fact]
    public void The_games_materials_have_words_names_and_say_which_are_armour()
    {
        Assert.True(HitMaterial.All.Count > 250);
        Assert.Equal(HitMaterial.All.Count, HitMaterial.All.Select(m => m.Id).Distinct().Count());
        Assert.All(HitMaterial.All, m =>
        {
            Assert.NotEqual(0u, m.Id);
            Assert.NotEmpty(m.Word);
            Assert.NotEmpty(m.DisplayName);
            Assert.NotNull(m.IsArmour);
        });
        // a player with no chest armour carries the game's default, which is its player leather: not armour
        var bare = new HitMaterial(PlayerLeather);
        Assert.Equal(("player_armor_leather", false), (bare.Word, bare.IsArmour!.Value));
        Assert.True(HitMaterial.Of("player_armor_plate").IsArmour);
        Assert.True(HitMaterial.Of("player_armor_chainmail").IsArmour);
        Assert.True(HitMaterial.Of("armor_fogger_armored").IsArmour);
        Assert.True(HitMaterial.PlateArmour.IsArmour);
        Assert.False(HitMaterial.Flesh.IsArmour);
        Assert.False(HitMaterial.Leather.IsArmour);
        Assert.False(HitMaterial.Of("armor_ancient").IsArmour);
        Assert.True(HitMaterial.TryFind("ARMOR_PLATE", out var found));
        Assert.Equal(HitMaterial.PlateArmour, found);
        Assert.False(HitMaterial.TryFind("adamantium", out _));
        Assert.Throws<ArgumentException>(() => HitMaterial.Of("adamantium"));
    }
}
