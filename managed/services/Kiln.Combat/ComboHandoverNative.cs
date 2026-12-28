// SPDX-License-Identifier: MIT
// kiln.combat.speed's combo hand-over members (native/core/abi/services/kiln_action_speed.h, appended since
// 0.2.0-dev.33.42 after creature_status; the table's version stays 1). Field order and types must match.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ComboHandoverNative
{
    public const int Ok = 0, ErrInvalidArgument = 1, ErrUnavailable = 3, ErrWrongThread = 4;

    // KILN_COMBO_RULE_*
    public const byte RulePlayer = 0, RuleClass = 1, RuleItem = 2;

    // KILN_COMBO_TRIGGER_*
    public const byte TriggerPrimary = 1, TriggerHeavy = 2, TriggerSpecial = 4, TriggerOther = 8, TriggerAll = 0x0F;  // kiln-game-value: not a game value: Kiln's own trigger bits

    /// <summary>KILN_COMBO_HANDOVER_RULES_MAX.</summary>
    public const int MaxRules = 8192;

    /// <summary>KilnComboHandoverRule.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Rule
    {
        public uint Entity;
        public uint Item;
        public byte RuleKind;
        public byte WeaponClass;
        public byte TriggerMask;
        public byte Reserved;
        public float Factor;
    }

    /// <summary>KilnComboHandoverStatus.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public uint Parts;
        public byte Active, Scaling, R0, R1;
        public uint Wraps;
        public uint Rules;
        public uint Reserved2;
        public ulong Scaled, Unmarked;
        public fixed byte Detail[256];
    }

    /// <summary>The members after creature_status (11 player + 5 creature = 16 pointers before these).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Members
    {
        public delegate* unmanaged[Cdecl]<Rule*, uint, int> SetComboHandover;
        public delegate* unmanaged[Cdecl]<Status*, int> ComboHandoverStatus;
    }

    internal const int PriorMembers = CreatureSpeedNative.PlayerMembers + 5;

    private static uint Through(int members) => (uint)(sizeof(ServiceHeader) + members * sizeof(nint));

    /// <summary>The combo hand-over members of kiln.combat.speed, or null for an older kiln-combat.dll or none.</summary>
    public static Members* M
    {
        get
        {
            var t = SpeedNative.T;
            if (t == null || t->Header.Size < Through(PriorMembers + 2)) return null;
            var m = (Members*)((byte*)t + Through(PriorMembers));
            return m->SetComboHandover != null && m->ComboHandoverStatus != null ? m : null;
        }
    }

    /// <summary>The native combo hand-over status, or null without the members.</summary>
    public static Status? Read()
    {
        var m = M;
        if (m == null || m->ComboHandoverStatus == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return m->ComboHandoverStatus(&s) == Ok ? s : null;
    }

    public static string Detail(Status s)
    {
        var p = s.Detail;
        var n = 0;
        while (n < 256 && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n).Trim().TrimEnd(';').Trim();
    }
}
