// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_nightlight.h (kiln.nightlight v1). Layouts are checked by size at run time.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class NightLightNative
{
    public const string Name = "kiln.nightlight";
    public const uint Version = 1;
    public const int Ok = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct Values
    {
        public uint Size;
        public float Moon, Sky, Ambient, FogGlow, EyeLimit;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Available, FogAvailable, Hooked, Drawing;
        public float Moon, Sky, Ambient, FogGlow, EyeLimit, EyeShare, Night, EyeBrightness, EyeExposure, EyeUsed, EyeBlack;
        public byte EyeKnown, LimitSource, SkyPercent, Reserved;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Values*, float, int> Set;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    public static (int Values, int Status, int Table) Sizes => (sizeof(Values), sizeof(Status), sizeof(Table));

    private static Table* _table;
    private static int _looked;

    /// <summary>The kiln.nightlight table, or null (dedicated server, or kiln-nightlight.dll missing).</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            if (Volatile.Read(ref _looked) != 0) return null;
            var t = Services.Get<Table>(Name, Version);
            if (t != null && (t->Header.Size < (uint)sizeof(Table) || Sizes != (24, 216, 24)))
            {
                NightLightLog.Warn($"kiln.nightlight's table is {t->Header.Size} bytes and this Kiln.Vfx expects {sizeof(Table)}: the night light is off");
                t = null;
            }
            _table = t;
            Volatile.Write(ref _looked, 1);
            return _table;
        }
    }

    /// <summary>The table's status; false without the table.</summary>
    public static bool Read(out Status status)
    {
        status = new Status { Size = (uint)sizeof(Status), Night = -1 };
        var t = T;
        if (t == null) return false;
        fixed (Status* p = &status) return t->GetStatus(p) == Ok;
    }
}

internal static class NightLightLog
{
    public static void Info(string text) => Backend.Current.Log(0, LogLevel.Info, "nightlight: " + text);
    public static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "nightlight: " + text);
    public static void Debug(string text) => Backend.Current.Log(0, LogLevel.Debug, "nightlight: " + text);
}
