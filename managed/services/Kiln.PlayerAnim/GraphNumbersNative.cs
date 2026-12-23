// SPDX-License-Identifier: MIT
// Mirror of the graph number rows of kiln.creatures' table (native/core/abi/services/kiln_creatures.h, appended at 456 since
// 1.0, and this screen's rows at 512; the table is 536 bytes with them). The stages that write the numbers are that
// service's, so ActorAnimations calls it.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class GraphNumbersNative
{
    public const string Service = "kiln.creatures";
    public const uint Version = 1;

    /// <summary>KILN_GRAPH_INPUT_APPLIED: written the last time the game ran the creature's locomotion.</summary>
    public const uint Applied = 1;
    /// <summary>KILN_GRAPH_INPUT_NO_PLACE.</summary>
    public const uint NoPlace = 2;
    /// <summary>KILN_GRAPH_INPUT_OUTRANKED.</summary>
    public const uint Outranked = 3;
    /// <summary>KILN_ERR_NOT_FOUND.</summary>
    public const int NotFound = 2;
    /// <summary>KILN_ERR_UNAVAILABLE.</summary>
    public const int Unavailable = 3;
    /// <summary>KILN_ANIM_STATE_RESTART_SHOWN.</summary>
    public const uint RestartShown = 1u << 1;
    /// <summary>KILN_SCREEN_NUMBER_NONE.</summary>
    public const uint NumberNone = 0;
    /// <summary>KILN_SCREEN_NUMBER_SHOWN.</summary>
    public const uint NumberShown = 2;

    /// <summary>KilnCreatureScreenGraph.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct Screen
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public uint State;
        [FieldOffset(8)] public float Seconds;
        [FieldOffset(12)] public float Value;
        [FieldOffset(16)] public uint Source;
        [FieldOffset(20)] public uint Waiting;
    }

    [StructLayout(LayoutKind.Explicit, Size = 536)]
    public struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(392)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, int> AnimStateSet;
        [FieldOffset(456)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, float, int, ulong*, NativeStr*, int> Hold;
        [FieldOffset(464)] public delegate* unmanaged[Cdecl]<ulong, ulong, float, int> Set;
        [FieldOffset(472)] public delegate* unmanaged[Cdecl]<ulong, ulong, int> Release;
        [FieldOffset(480)] public delegate* unmanaged[Cdecl]<ulong, ulong, uint*, int> HoldState;
        [FieldOffset(488)] public delegate* unmanaged[Cdecl]<uint, uint, float*, int> Get;
        [FieldOffset(496)] public delegate* unmanaged[Cdecl]<uint, uint*, int> State;
        [FieldOffset(504)] public delegate* unmanaged[Cdecl]<uint, Guid*, int> GraphOf;
        [FieldOffset(512)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, float, NativeStr*, int> Show;
        [FieldOffset(520)] public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> Hide;
        [FieldOffset(528)] public delegate* unmanaged[Cdecl]<uint, uint, Screen*, int> ScreenGet;
    }

    /// <summary>The table, or null: no kiln.creatures, or one older than 0.2.0-dev.33.28.</summary>
    public static Table* Get() => Services.Get<Table>(Service, Version);
}
