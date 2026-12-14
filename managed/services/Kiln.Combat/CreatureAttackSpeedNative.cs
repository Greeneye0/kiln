// SPDX-License-Identifier: MIT
// kiln.combat.speed's creature members (native/core/abi/services/kiln_action_speed.h, appended since 0.2.0-dev.33.3 after
// registry_item_rates; the table's version stays 1). Field order and types must match. The members sit after the
// players' eleven (SpeedNative.Table): they are read through a pointer past those, so SpeedNative.Table keeps its shipped
// size.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class CreatureSpeedNative
{
    public const int Ok = 0, ErrInvalidArgument = 1, ErrNotFound = 2, ErrUnavailable = 3, ErrWrongThread = 4;

    /// <summary>KILN_ECS_ERR_BUSY (kiln_world.h): the ledger had no answer now.</summary>
    public const int ErrBusy = 103;

    // KILN_CREATURE_SPEED_*
    public const uint Authority = 1, Presentation = 2, Ledger = 4;

    /// <summary>KILN_CREATURE_SPEED_ROWS_MAX, KILN_CREATURE_SPEED_INSTANCES_MAX.</summary>
    public const int MaxRows = 1024, MaxInstances = 4096;

    /// <summary>KILN_CREATURE_SPEED_RATE_FLOOR, KILN_CREATURE_SPEED_RATE_CEIL: the clock's arithmetic domain.</summary>
    public const double RateFloor = 1e-6, RateCeil = 1e6;

    /// <summary>KilnCreatureRate.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Rate
    {
        public uint Entity;
        public uint Incarnation;
        public float Value;
        public uint Reserved;
    }

    /// <summary>KilnCreatureInstance.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Instance
    {
        public uint Entity;
        public uint Sequence;
        public long TriggerTime;
        public float Rate;
        public uint LocalIncarnation;
    }

    /// <summary>KilnCreatureSpeedStatus.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public uint Parts;
        public uint Rows, Attacks, Instances, Remote, Dropped, Reserved;
        public ulong AuthorityScaled, PresentationScaled, Kept, Gone, Busy, Full, Unmarked;
        public fixed byte Detail[256];
    }

    /// <summary>The members after registry_item_rates.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Members
    {
        public delegate* unmanaged[Cdecl]<Rate*, uint, int> SetCreatureRates;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> CreatureIncarnation;
        public delegate* unmanaged[Cdecl]<Instance*, uint, uint*, int> CreatureInstances;
        public delegate* unmanaged[Cdecl]<Instance*, uint, int> SetRemoteCreatureInstances;
        public delegate* unmanaged[Cdecl]<Status*, int> CreatureStatus;
    }

    /// <summary>The players' members before these (header + 11 function pointers).</summary>
    internal const int PlayerMembers = 11;

    private static uint Through(int members) => (uint)(sizeof(ServiceHeader) + members * sizeof(nint));

    /// <summary>The creature members of kiln.combat.speed, or null for a kiln-combat.dll older than 0.2.0-dev.33.3 (its table
    /// ends at registry_item_rates) or none.</summary>
    public static Members* M
    {
        get
        {
            var t = SpeedNative.T;
            if (t == null || t->Header.Size < Through(PlayerMembers + 5)) return null;
            var m = (Members*)((byte*)t + Through(PlayerMembers));
            return m->SetCreatureRates != null && m->CreatureIncarnation != null && m->CreatureInstances != null &&
                m->SetRemoteCreatureInstances != null && m->CreatureStatus != null ? m : null;
        }
    }

    /// <summary>The native creature status, or null without the members.</summary>
    public static Status? Read()
    {
        var m = M;
        if (m == null || m->CreatureStatus == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return m->CreatureStatus(&s) == Ok ? s : null;
    }

    public static string Detail(Status s)
    {
        var p = s.Detail;
        var n = 0;
        while (n < 256 && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n).Trim().TrimEnd(';').Trim();
    }
}
