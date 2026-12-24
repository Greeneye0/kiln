// SPDX-License-Identifier: MIT
// The native kiln.combat.speed table (native/core/abi/services/kiln_action_speed.h). Field order and types must match.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class SpeedNative
{
    public const string Name = "kiln.combat.speed";
    public const uint Version = 1;
    /// <summary>KILN_ACTION_KINDS: the kinds of set_rates, Rate and Status.Defaults (fixed: they shipped).</summary>
    public const int Kinds = 3;

    /// <summary>KILN_ACTION_KINDS_ALL: every kind this Kiln names (set_rates_n; since 0.2.0-dev.32.37: Staff 3, Wand 4).</summary>
    public const int AllKinds = 5;
    public const int Ok = 0, ErrInvalidArgument = 1, ErrUnavailable = 3, ErrWrongThread = 4;

    // KILN_SPEED_*
    public const uint Sequence = 1, Graph = 2, Bow = 4, Sampling = 8, Prediction = 0x10, Presentation = 0x20, Wraps = 0x40,
        Items = 0x80, Classes = 0x100, Cast = 0x200, ComboHandover = 0x400;

    // KILN_ACTION_CLASSES, KILN_ACTION_CLASS_RATES_MAX (since 0.2.0-dev.32.9)
    public const int MaxClasses = 32, MaxClassRates = 65 * MaxClasses;

    // KILN_ACTION_ITEM_RATES_MAX (since 0.2.0-dev.32.37)
    public const int MaxItemRates = 8192;

    /// <summary>KilnActionItemRate (since 0.2.0-dev.32.37).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ItemRate
    {
        public uint Item;
        public float Rate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rate
    {
        public uint Entity;
        public fixed float Rates[Kinds];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ItemKind
    {
        public uint Item;
        public byte Kind, WeaponClass, R1, R2;  // WeaponClass: since 0.2.0-dev.32.9 (was reserved, 0)
    }

    /// <summary>KilnActionWeaponClass.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WeaponClassInfo
    {
        public byte Id, R0, R1, R2;
        public uint Category;
        public uint Items;
        public fixed byte Name[32];
    }

    /// <summary>KilnActionClassRate.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ClassRate
    {
        public uint Entity;
        public byte WeaponClass, R0, R1, R2;
        public float Rate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public uint Parts;
        public byte Active, Scaling, R0, R1;
        public uint Wraps;
        public fixed float Defaults[Kinds];
        public uint Players;
        public uint Items;
        public ulong SequenceScaled, GraphScaled, BowScaled, Unmarked;
        public fixed byte Detail[256];
        // ---- appended since 0.2.0-dev.32.37 (an older kiln-combat.dll leaves them 0) ----
        public uint KindsKnown, Reserved2;
        public ulong CastScaled;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<float*, Rate*, uint, int> SetRates;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ItemKind*, uint, uint*, int> ItemKinds;
        public delegate* unmanaged[Cdecl]<ItemKind*, uint, int> SetItemKinds;
        // ---- weapon classes: appended since 0.2.0-dev.32.9 (check Header.Size: HasClasses) ----
        public delegate* unmanaged[Cdecl]<ClassRate*, uint, int> SetClassRates;
        public delegate* unmanaged[Cdecl]<WeaponClassInfo*, uint, uint*, int> WeaponClasses;
        public delegate* unmanaged[Cdecl]<WeaponClassInfo*, uint, int> SetWeaponClasses;
        // ---- the game's own combo speed: appended since 0.2.0-dev.32.9 (check Header.Size: HasCombo) ----
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, ComboSpeed*, int> ComboSpeed;
        // ---- more action kinds: appended since 0.2.0-dev.32.37 (check Header.Size: HasRatesN) ----
        public delegate* unmanaged[Cdecl]<uint, float*, uint*, float*, uint, int> SetRatesN;
        // ---- item factors: appended since 0.2.0-dev.32.37 (check Header.Size: HasItemRates) ----
        public delegate* unmanaged[Cdecl]<ItemRate*, uint, int> SetItemRates;
        public delegate* unmanaged[Cdecl]<ItemRate*, uint, uint*, uint*, int> RegistryItemRates;
    }

    /// <summary>KilnActionComboSpeed.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ComboSpeed
    {
        public uint Size, Links, DefaultLinks, SkillCount;
        public long DefaultNs, ChainNs;
        public double Factor;
        public fixed uint Skills[8];
    }

    // the table's size through its n-th function pointer
    private static uint Through(int members) => (uint)(sizeof(ServiceHeader) + members * sizeof(nint));
    /// <summary>The table has set_rates_n, so staffs and wands (a kiln-combat.dll of 0.2.0-dev.32.37 or later).</summary>
    public static bool HasRatesN(Table* t) => t != null && t->Header.Size >= Through(9);

    /// <summary>The table has combo_speed (a kiln-combat.dll of 0.2.0-dev.32.9 or later).</summary>
    public static bool HasCombo(Table* t) => t != null && t->Header.Size >= Through(8);

    /// <summary>The table has the weapon class members (a kiln-combat.dll of 0.2.0-dev.32.9 or later).</summary>
    public static bool HasClasses(Table* t) => t != null && t->Header.Size >= Through(7);

    /// <summary>The table has the item factor members (a kiln-combat.dll of 0.2.0-dev.32.37 or later).</summary>
    public static bool HasItemRates(Table* t) => t != null && t->Header.Size >= Through(11);

    public static string NameOf(WeaponClassInfo* c)
    {
        var p = c->Name;
        var n = 0;
        while (n < 32 && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n);
    }

    private static Table* _t;

    /// <summary>The table, or null when kiln.combat.speed is not there (an older kiln-combat.dll, or none).</summary>
    public static Table* T => _t != null ? _t : _t = Services.Get<Table>(Name, Version);

    /// <summary>The native status, or null without the table.</summary>
    public static Status? Read()
    {
        var t = T;
        if (t == null || t->GetStatus == null) return null;
        var s = new Status { Size = (uint)sizeof(Status) };
        return t->GetStatus(&s) == Ok ? s : null;
    }

    public static string Detail(Status s)
    {
        var p = s.Detail;
        var n = 0;
        while (n < 256 && p[n] != 0) n++;
        return System.Text.Encoding.UTF8.GetString(p, n).Trim().TrimEnd(';').Trim();
    }
}
