// SPDX-License-Identifier: MIT
// The native kiln.combat table (native/core/abi/services/kiln_combat.h). Field order and types must match the C header.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class CombatNative
{
    public const string Name = "kiln.combat";
    public const uint Version = 1;
    public const int Ok = 0, ErrInvalidArgument = 1, ErrNotFound = 2, ErrUnavailable = 3, ErrWrongThread = 4, ErrRevoked = 6;

    public const uint Hurt = 1, Heal = 2, Damaged = 3, Died = 4, Respawned = 5, Drops = 6, Knockback = 7, Fall = 8, Revived = 9, Blocked = 10, Parried = 11;
    public const byte HealHit = 0, HealKiln = 1, HealRegeneration = 2, HealAttribute = 3;
    public static uint Mask(uint kind) => 1u << (int)kind;

    public const uint DamageForceInterrupt = 0x01, DamageSilent = 0x02, DamageAsGameHit = 0x04, DamageKill = 0x08, DamageNoCredit = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Health
    {
        public uint Size;
        public int Current, Max;
        public byte Dead, HasActor, Invulnerable, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DamageRequest
    {
        public uint Size;
        public uint Target, Attacker, Source;
        public int Amount;
        public ushort Reaction;
        public byte PushBack, Reserved0;
        public uint Flags;
        public float Aggro;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HitStatus
    {
        public uint Size;
        public uint State;
        public int HealthBefore, HealthAfter;
        public byte KillingBlow, R0, R1, R2;
        public uint Steps;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public uint Size;
        public uint Kind;
        public ulong Id;
        public uint Target, Part, Attacker, Source;
        public int Amount;
        public int HealthBefore, HealthAfter, HealthMax;
        public uint HitFlags;
        public ushort DamageTypes, Reaction;
        public byte AttackCategory, WeaponCategory, Origin, Lethal;
        public byte Canceled, IsPlayer, R0, R1;
        public uint ImpactId;
        public Vec3 Position;
        public ulong Step;
        // added later in v1
        public Vec3 Direction;
        public float FallDistance, FallFraction;
        public byte PushBack, Cause, R2, R3;
        public uint ProgramId;
        // since 0.2.0-dev.33.28: the hit's two keen::MaterialFeedbackId (HitMaterial)
        public uint MaterialA, MaterialB;
        // since mod API 0.2.80: custom joint-attached hit shape (kiln.creatures hit_shapes)
        public float HitShapeDamageFactor;
        public byte HitShapePresent, R4, R5, R6;
        public fixed byte HitShapeName[64];
        // since 0.2.0-dev.33.42: BLOCKED and PARRIED
        public int Stamina;
        public uint WeaponCategoryId;
    }

    public static readonly uint MinEventSize = (uint)Marshal.OffsetOf<Event>(nameof(Event.Direction));

    // the bytes the hit shape fields need: an event that ends there (before 0.2.0-dev.33.42) still has its shape
    private static readonly uint HitShapeEnd = (uint)Marshal.OffsetOf<Event>(nameof(Event.Stamina));

    internal static string? ReadHitShapeName(in Event e)
    {
        if (e.Size != 0 && e.Size < HitShapeEnd) return null;
        if (e.HitShapePresent == 0) return null;
        ref var r = ref Unsafe.AsRef(in e);
        var span = MemoryMarshal.CreateReadOnlySpan(ref r.HitShapeName[0], 64);
        var nul = span.IndexOf((byte)0);
        if (nul >= 0) span = span[..nul];
        return span.Length == 0 ? null : Encoding.UTF8.GetString(span);
    }

    internal static float ReadHitShapeDamageFactor(in Event e) =>
        (e.Size == 0 || e.Size >= HitShapeEnd) && e.HitShapePresent != 0 &&
        float.IsFinite(e.HitShapeDamageFactor) && e.HitShapeDamageFactor >= 0f
            ? e.HitShapeDamageFactor
            : 1f;

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Health, Hits, Deaths, Holding;
        public uint Interest;
        public ulong HitsSeen, HitsHeld, HitsReleased, HitsCanceled, HitsModified, KilnHits, GodBlocked, GodRestored,
            DeathsSeen, EventsDelivered;
        public uint Invulnerable, Reserved;
        public ulong GameDiedEvents, HitsDeferred, DropsSeen, DropsCanceled, RepeatHits;
        // added later in v1
        public byte Falls, Regen, AttrHeals, Revives, Blocks, Parries, R3, R4;
        public ulong FallsSeen, FallsCanceled, FallsModified, RegenSeen, RegenCanceled, AttrHealsSeen, AttrHealsCorrected,
            KnockbacksSeen, KnockbacksModified;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, Health*, int> GetHealth;
        public delegate* unmanaged[Cdecl]<uint, int, int*, int> SetHealth;
        public delegate* unmanaged[Cdecl]<uint, int, int*, int> Heal;
        public delegate* unmanaged[Cdecl]<ulong, DamageRequest*, ulong*, int> Damage;
        public delegate* unmanaged[Cdecl]<ulong, HitStatus*, int> HitStatus;
        public delegate* unmanaged[Cdecl]<ulong, uint, byte, int> SetInvulnerable;
        public delegate* unmanaged[Cdecl]<uint, byte> Invulnerable;
        public delegate* unmanaged[Cdecl]<ulong, int> ReleaseOwner;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<Event*, uint, void*, uint>, void*, int> SetListener;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    /// <summary>Attribute kinds (KILN_ATTR_*), also the values of <see cref="GameAttribute"/>.</summary>
    public const uint AttrHealth = 1, AttrStamina = 2, AttrMana = 3, AttrBodyHeat = 4, AttrOxygen = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct AttributeIds
    {
        public uint Size, Kind, CurrentId, MinId, MaxId, Component;
        public byte GameClamp, R0, R1, R2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AttributeValue
    {
        public uint Size, Id, Kind, CurrentId, MaxId;
        public int Value, Current, Min, Max;
        public byte HasMin, HasMax, IsCurrent, R0;
    }

    /// <summary>The whole v2 table: v1 followed by the attribute functions. Use it only when the header's size says the
    /// native service has them (an older runtime publishes v1).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV2
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<uint, AttributeIds*, int> AttributeIdsFn;
        public delegate* unmanaged[Cdecl]<uint, uint, AttributeValue*, int> AttributeGet;
        public delegate* unmanaged[Cdecl]<uint, uint, int, AttributeValue*, int> AttributeSet;
        public delegate* unmanaged[Cdecl]<uint, uint, int, AttributeValue*, int> AttributeAdd;
    }

    /// <summary>Since 0.2.0-dev.27 (appended): the entity filter of held hits.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV3
    {
        public TableV2 V2;
        public delegate* unmanaged[Cdecl]<uint*, uint, uint, int> HoldFilter;  // entities, count, interest bits to turn on now
    }

    /// <summary>Since 0.2.0-dev.32 round 3 (appended): the writes with the caller's owner, journaled by the Gate's
    /// creatureState under the calling mod (set_health_by, heal_by, attribute_set_by, attribute_add_by).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV4
    {
        public TableV3 V3;
        public delegate* unmanaged[Cdecl]<ulong, uint, int, int*, int> SetHealthBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, int, int*, int> HealBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int, AttributeValue*, int> AttributeSetBy;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int, AttributeValue*, int> AttributeAddBy;
    }

    /// <summary>KilnMaxHealth (kiln_combat.h, 32 bytes): an entity's maximum health and Kiln's raise of it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MaxHealth
    {
        public uint Size, Refusal;
        public int Current, Max, Natural, Bonus, Target, OwnTarget;
    }

    /// <summary>Since 0.2.0-dev.32.11 (appended): raising a creature's maximum health (max_health_raise, _release, _get).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV5
    {
        public TableV4 V4;
        public delegate* unmanaged[Cdecl]<ulong, uint, int, MaxHealth*, int> MaxHealthRaise;
        public delegate* unmanaged[Cdecl]<ulong, uint, MaxHealth*, int> MaxHealthRelease;
        public delegate* unmanaged[Cdecl]<ulong, uint, MaxHealth*, int> MaxHealthGet;
    }

    /// <summary>Since 0.2.0-dev.32.37 (appended after the inline-hit and environment functions, which Kiln.Combat does not
    /// call): drop_claim, a death drop claimed before a player first opens it (kiln#244).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TableV6
    {
        public TableV5 V5;
        public nint HitSubscribe, HitUnsubscribe, EnvironmentSubscribe, EnvironmentUnsubscribe, EnvironmentStatus;
        public delegate* unmanaged[Cdecl]<uint, Event*, int> DropClaim;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ShroudGain
    {
        public uint Size;
        public ShroudTimeOutcome Outcome;
        public int Before, After, Maximum, AppliedSeconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableV7
    {
        public TableV6 V6;
        public delegate* unmanaged[Cdecl]<byte> ShroudTimeAvailable;
        public delegate* unmanaged[Cdecl]<ulong, PlayerStates.Native.InputSessionData*, int, uint, ShroudGain*, int> RestoreShroudTimeBy;
    }

    public static TableV7* V7
    {
        get
        {
            var t = (TableV7*)T;
            return t != null && ((Table*)t)->Header.Size >= (uint)sizeof(TableV7) &&
                t->ShroudTimeAvailable != null && t->RestoreShroudTimeBy != null ? t : null;
        }
    }

    /// <summary>The table with drop_claim, or null (kiln.combat missing, or a runtime before 0.2.0-dev.32.37).</summary>
    public static TableV6* V6
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV6)) return null;
            return (TableV6*)t;
        }
    }

    /// <summary>The table with the max-health functions, or null (kiln.combat missing, or a runtime before 0.2.0-dev.32.11).</summary>
    public static TableV5* V5
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV5)) return null;
            return (TableV5*)t;
        }
    }

    /// <summary>The table with the owner-carrying writes, or null (kiln.combat missing, or a runtime before the Gate's).</summary>
    public static TableV4* V4
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV4)) return null;
            return (TableV4*)t;
        }
    }

    /// <summary>The table with hold_filter, or null (kiln.combat missing, or an older runtime's).</summary>
    public static TableV3* V3
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV3)) return null;
            return (TableV3*)t;
        }
    }

    private static Table* _t;

    /// <summary>The v3 table if kiln.combat was found already; never asks the backend (EntityWatch's push runs on every
    /// subscription, in the subscribing mod's code: a test kit would count a lookup there as that mod needing kiln.combat).</summary>
    public static TableV3* V3Found => _t != null && _t->Header.Size >= (uint)sizeof(TableV3) ? (TableV3*)_t : null;

    /// <summary>The table, or null when kiln.combat is not loaded (looked up again until it is found).</summary>
    public static Table* T => _t != null ? _t : _t = Services.Get<Table>(Name, Version);

    /// <summary>The v2 table (attributes), or null when kiln.combat is missing or an older runtime's v1.</summary>
    public static TableV2* V2
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)sizeof(TableV2)) return null;
            return (TableV2*)t;
        }
    }

    public static TableV2* RequireV2(string api)
    {
        var t = V2;
        if (t != null) return t;
        throw T == null
            ? CombatCaps.Off(CombatCaps.Service, $"{api}: kiln.combat is not available on this server build")
            : CombatCaps.Off(CombatCaps.Attributes, $"{api}: this Kiln runtime's kiln.combat has no attribute functions (update Kiln)");
    }

    // The Shroud pair and checked restore reserve all other errors for an uncertain write.
    internal static bool RefusedBeforeWrite(int rc) =>
        rc is ErrInvalidArgument or ErrNotFound or ErrUnavailable or ErrWrongThread or ErrRevoked;

    public static string DescribeAttribute(int rc) => rc switch
    {
        1 => "unknown attribute id, or not a current value (the maximum and computed values are the game's to change)",
        2 => "no such entity, or it has no such attribute",
        3 => "the attribute pair is unavailable or no server world is running",
        4 => "outside a safe server tick callback",
        6 => "the calling owner was revoked",
        7 => "attribute access failed. A write may be indeterminate. Do not retry it automatically",
        _ => $"error {rc}",
    };

    public static Table* Require(string api) =>
        T != null ? T : throw CombatCaps.Off(CombatCaps.Service, $"{api}: kiln.combat is not available on this server build");

    public static string Describe(int rc) => rc switch
    {
        1 => "invalid argument",
        2 => "no such entity (or it has no health)",
        3 => "unavailable on this build or the world is not running",
        4 => "not on the tick thread",
        _ => $"error {rc}",
    };
}
