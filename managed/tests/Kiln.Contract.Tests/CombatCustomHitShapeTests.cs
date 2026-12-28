// SPDX-License-Identifier: MIT
// Custom joint-attached hit shapes metadata on EntityHurtEvent, EntityKnockbackEvent and EntityDamagedEvent (since mod API 0.2.80).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class CombatCustomHitShapeTests : FakeTableTest
{
    private static nint _listener;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetListener(delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint> fn, void* user)
    {
        _listener = (nint)fn;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeStatus(CombatNative.Status* s)
    {
        s->Health = s->Hits = 1;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeRelease(ulong owner) => 0;

    public CombatCustomHitShapeTests()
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

    private static CombatNative.Event MakeEvent(uint kind, int amount, bool present, string? name, float factor, ulong id = 1)
    {
        var ev = new CombatNative.Event
        {
            Size = (uint)sizeof(CombatNative.Event),
            Kind = kind,
            Id = id,
            Target = 400,
            Part = present ? 401u : 400u,
            Attacker = 1,
            Source = 2,
            Amount = amount,
            HealthBefore = 100,
            HealthAfter = Math.Max(0, 100 - amount),
            HealthMax = 100,
            PushBack = 10,
            Reaction = (ushort)HitReaction.Light,
            HitShapePresent = present ? (byte)1 : (byte)0,
            HitShapeDamageFactor = factor,
        };
        if (present && !string.IsNullOrEmpty(name))
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            var n = Math.Min(bytes.Length, 63);
            for (var i = 0; i < n; i++) ev.HitShapeName[i] = bytes[i];
        }
        return ev;
    }

    [Fact]
    public void Event_struct_is_232_bytes_and_reports_hit_shape_name_and_damage_factor()
    {
        Assert.Equal(232, sizeof(CombatNative.Event));

        var hurts = new List<EntityHurtEvent>();
        var kbs = new List<EntityKnockbackEvent>();
        var damaged = new List<EntityDamagedEvent>();
        using var a = Events.On<EntityHurtEvent>(e =>
        {
            hurts.Add(e);
            if (e.HitShapeName == "guard_claw") e.Amount = 15;  // mod hook overrides 0x damage to 15
        });
        using var b = Events.On<EntityKnockbackEvent>(kbs.Add);
        using var c = Events.On<EntityDamagedEvent>(damaged.Add);

        var batch = new[]
        {
            MakeEvent(CombatNative.Hurt, 200, true, "head", 2.0f, 1),
            MakeEvent(CombatNative.Knockback, 200, true, "head", 2.0f, 1),
            MakeEvent(CombatNative.Damaged, 200, true, "head", 2.0f, 2),
            MakeEvent(CombatNative.Hurt, 0, true, "guard_claw", 0.0f, 3),
            MakeEvent(CombatNative.Hurt, 150, true, null, 1.5f, 4),
            MakeEvent(CombatNative.Hurt, 100, false, null, 0.0f, 5),
        };

        Assert.True(Combat.EnsureListener());
        fixed (CombatNative.Event* p = batch)
            ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(p, (uint)batch.Length, null);

        Assert.Equal(4, hurts.Count);
        Assert.Equal(("head", 2.0f, 200), (hurts[0].HitShapeName, hurts[0].HitShapeDamageFactor, hurts[0].Amount));
        Assert.Equal(("guard_claw", 0.0f, 0, 15), (hurts[1].HitShapeName, hurts[1].HitShapeDamageFactor, hurts[1].OriginalAmount, hurts[1].Amount));
        Assert.Equal(15, batch[3].Amount);  // hook override written back to native event!
        Assert.Null(hurts[2].HitShapeName);
        Assert.Equal(1.5f, hurts[2].HitShapeDamageFactor);
        Assert.Null(hurts[3].HitShapeName);
        Assert.Equal(1.0f, hurts[3].HitShapeDamageFactor);  // absent shape defaults to 1.0

        var kb = Assert.Single(kbs);
        Assert.Equal(("head", 2.0f), (kb.HitShapeName, kb.HitShapeDamageFactor));

        var dmg = Assert.Single(damaged);
        Assert.Equal(("head", 2.0f), (dmg.HitShapeName, dmg.HitShapeDamageFactor));
    }

    [Fact]
    public void Listener_steps_over_older_152_byte_native_events_and_writes_back_without_overflow()
    {
        const int oldStride = 152;
        Assert.Equal(oldStride, (int)Marshal.OffsetOf<CombatNative.Event>(nameof(CombatNative.Event.HitShapeDamageFactor)));

        var hurts = new List<EntityHurtEvent>();
        using var sub = Events.On<EntityHurtEvent>(e =>
        {
            hurts.Add(e);
            if (e.Amount == 42)
            {
                e.Amount = 77;
                e.SourceMaterial = new HitMaterial(555);
            }
        });

        // Two packed 152-byte events followed by 0xDD guard bytes that must stay untouched.
        var raw = new byte[oldStride * 2 + 64];
        Array.Fill(raw, (byte)0xDD);

        var e0 = MakeEvent(CombatNative.Hurt, 42, true, "ignored_past_152", 9.0f, 10);
        e0.Size = oldStride;
        e0.MaterialA = 111;
        e0.MaterialB = 222;
        var e1 = MakeEvent(CombatNative.Hurt, 99, true, "also_past_152", 3.0f, 20);
        e1.Size = oldStride;
        e1.MaterialA = 333;
        e1.MaterialB = 444;

        fixed (byte* pRaw = raw)
        {
            Buffer.MemoryCopy(&e0, pRaw, oldStride, oldStride);
            Buffer.MemoryCopy(&e1, pRaw + oldStride, oldStride, oldStride);

            Assert.True(Combat.EnsureListener());
            var interest = ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(
                (CombatNative.Event*)pRaw, 2, null);
            Assert.NotEqual(0u, interest);

            // Verify write-back landed inside event 0 and event 1 was untouched.
            CombatNative.Event back0 = default, back1 = default;
            Buffer.MemoryCopy(pRaw, &back0, sizeof(CombatNative.Event), oldStride);
            Buffer.MemoryCopy(pRaw + oldStride, &back1, sizeof(CombatNative.Event), oldStride);
            Assert.Equal((uint)oldStride, back0.Size);
            Assert.Equal(77, back0.Amount);
            Assert.Equal(555u, back0.MaterialA);
            Assert.Equal(222u, back0.MaterialB);
            Assert.Equal(99, back1.Amount);
            Assert.Equal(333u, back1.MaterialA);
        }

        for (var i = oldStride * 2; i < raw.Length; i++)
            Assert.Equal((byte)0xDD, raw[i]);

        Assert.Equal(2, hurts.Count);
        Assert.Equal((42, 77, (string?)null, 1.0f), (hurts[0].OriginalAmount, hurts[0].Amount, hurts[0].HitShapeName, hurts[0].HitShapeDamageFactor));
        Assert.Equal((99, 99, (string?)null, 1.0f), (hurts[1].OriginalAmount, hurts[1].Amount, hurts[1].HitShapeName, hurts[1].HitShapeDamageFactor));
    }

    [Fact]
    public void Listener_reads_a_224_byte_event_whole()
    {
        const int oldStride = 224;  // 0.2.0-dev.33.37 to 33.41: it ends with the hit shape's name
        Assert.Equal(oldStride, (int)Marshal.OffsetOf<CombatNative.Event>(nameof(CombatNative.Event.Stamina)));
        var hurts = new List<EntityHurtEvent>();
        using var sub = Events.On<EntityHurtEvent>(e =>
        {
            hurts.Add(e);
            e.Amount = 77;
        });
        var raw = new byte[oldStride * 2 + 64];
        Array.Fill(raw, (byte)0xDD);
        var e0 = MakeEvent(CombatNative.Hurt, 42, true, "head", 2.0f, 10);
        var e1 = MakeEvent(CombatNative.Hurt, 99, true, "claw", 3.0f, 20);
        e0.Size = e1.Size = oldStride;
        fixed (byte* pRaw = raw)
        {
            Buffer.MemoryCopy(&e0, pRaw, oldStride, oldStride);
            Buffer.MemoryCopy(&e1, pRaw + oldStride, oldStride, oldStride);
            Assert.True(Combat.EnsureListener());
            ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)((CombatNative.Event*)pRaw, 2, null);
            Assert.Equal(77, ((CombatNative.Event*)pRaw)->Amount);
            Assert.Equal(77, ((CombatNative.Event*)(pRaw + oldStride))->Amount);
        }
        for (var i = oldStride * 2; i < raw.Length; i++) Assert.Equal((byte)0xDD, raw[i]);
        Assert.Equal([("head", 2.0f, 42), ("claw", 3.0f, 99)], hurts.Select(h => (h.HitShapeName, h.HitShapeDamageFactor, h.OriginalAmount)));
    }

    [Fact]
    public void Listener_steps_over_future_larger_native_events_and_preserves_trailing_bytes()
    {
        const int futureStride = 256;
        var hurts = new List<EntityHurtEvent>();
        using var sub = Events.On<EntityHurtEvent>(e =>
        {
            hurts.Add(e);
            e.Amount = 123;
        });

        var raw = new byte[futureStride * 2];
        Array.Fill(raw, (byte)0xAB);

        var e0 = MakeEvent(CombatNative.Hurt, 50, true, "head", 2.0f, 30);
        e0.Size = futureStride;
        var e1 = MakeEvent(CombatNative.Hurt, 60, true, "tail", 0.5f, 31);
        e1.Size = futureStride;

        fixed (byte* pRaw = raw)
        {
            Buffer.MemoryCopy(&e0, pRaw, sizeof(CombatNative.Event), sizeof(CombatNative.Event));
            Buffer.MemoryCopy(&e1, pRaw + futureStride, sizeof(CombatNative.Event), sizeof(CombatNative.Event));

            Assert.True(Combat.EnsureListener());
            var interest = ((delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener)(
                (CombatNative.Event*)pRaw, 2, null);
            Assert.NotEqual(0u, interest);

            Assert.Equal(123, ((CombatNative.Event*)pRaw)->Amount);
            Assert.Equal(123, ((CombatNative.Event*)(pRaw + futureStride))->Amount);
        }

        // Trailing bytes 232..256 of both events must survive intact.
        for (var i = sizeof(CombatNative.Event); i < futureStride; i++)
        {
            Assert.Equal((byte)0xAB, raw[i]);
            Assert.Equal((byte)0xAB, raw[futureStride + i]);
        }

        Assert.Equal(2, hurts.Count);
        Assert.Equal(("head", 2.0f), (hurts[0].HitShapeName, hurts[0].HitShapeDamageFactor));
        Assert.Equal(("tail", 0.5f), (hurts[1].HitShapeName, hurts[1].HitShapeDamageFactor));
    }

    [Fact]
    public void Listener_writes_hook_changes_back_into_144_byte_event_without_overflow_and_rejects_bad_sizes()
    {
        const int stride144 = 144;
        Assert.Equal(stride144, (int)Marshal.OffsetOf<CombatNative.Event>(nameof(CombatNative.Event.MaterialA)));

        var hurts = new List<EntityHurtEvent>();
        using var sub = Events.On<EntityHurtEvent>(e =>
        {
            hurts.Add(e);
            e.Amount = 88;
            e.SourceMaterial = new HitMaterial(999);  // past byte 144: must not overflow
        });

        var raw = new byte[stride144 * 2 + 32];
        Array.Fill(raw, (byte)0xEE);
        var e0 = MakeEvent(CombatNative.Hurt, 30, true, "head", 2.0f, 40);
        e0.Size = stride144;
        var e1 = MakeEvent(CombatNative.Hurt, 35, false, null, 1.0f, 41);
        e1.Size = stride144;

        Assert.True(Combat.EnsureListener());
        var listener = (delegate* unmanaged[Cdecl]<CombatNative.Event*, uint, void*, uint>)_listener;
        fixed (byte* pRaw = raw)
        {
            Buffer.MemoryCopy(&e0, pRaw, stride144, stride144);
            Buffer.MemoryCopy(&e1, pRaw + stride144, stride144, stride144);
            var interest = listener((CombatNative.Event*)pRaw, 2, null);
            Assert.NotEqual(0u, interest);

            CombatNative.Event back0 = default, back1 = default;
            Buffer.MemoryCopy(pRaw, &back0, sizeof(CombatNative.Event), stride144);
            Buffer.MemoryCopy(pRaw + stride144, &back1, sizeof(CombatNative.Event), stride144);
            Assert.Equal(88, back0.Amount);
            Assert.Equal(88, back1.Amount);
        }
        for (var i = stride144 * 2; i < raw.Length; i++) Assert.Equal((byte)0xEE, raw[i]);
        Assert.Equal(2, hurts.Count);
        Assert.All(hurts, h => { Assert.Null(h.HitShapeName); Assert.Equal(1.0f, h.HitShapeDamageFactor); });

        // Wrong event sizes (0, 64, >65536) and null pointer with count > 0 are refused cleanly without firing hooks.
        hurts.Clear();
        foreach (var badSize in new uint[] { 0u, 64u, 100000u })
        {
            var bad = new byte[224];
            Array.Fill(bad, (byte)0xAA);
            fixed (byte* pBad = bad)
            {
                ((CombatNative.Event*)pBad)->Size = badSize;
                Assert.Equal(0u, listener((CombatNative.Event*)pBad, 1, null));
            }
            for (var i = 4; i < bad.Length; i++) Assert.Equal((byte)0xAA, bad[i]);
        }
        Assert.Equal(0u, listener(null, 1, null));
        Assert.Empty(hurts);
    }
}
