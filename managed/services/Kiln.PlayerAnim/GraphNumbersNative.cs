// SPDX-License-Identifier: MIT
// Mirror of the graph number rows of kiln.creatures' table (native/core/abi/services/kiln_creatures.h, appended at 456 since
// 1.0, and this screen's rows at 512; the table is 536 bytes with them), and of the two rows that say where in its clip a
// creature is (at 616). The stages that write the numbers are that service's, so ActorAnimations calls it.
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
    /// <summary>KILN_ERR_WRONG_THREAD.</summary>
    public const int WrongThread = 4;
    /// <summary>KILN_CLIP_TIME_F_LOOPS.</summary>
    public const uint ClipLoops = 1;
    /// <summary>KILN_CLIP_TIME_F_FADING.</summary>
    public const uint ClipFading = 2;
    /// <summary>KILN_CLIP_TIME_F_LENGTH.</summary>
    public const uint ClipHasLength = 4;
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

    /// <summary>KilnCreatureClipTime.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public struct ClipTime
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public uint Status;
        [FieldOffset(8)] public float Share;
        [FieldOffset(12)] public float Length;
        [FieldOffset(16)] public uint State;
        [FieldOffset(20)] public uint Node;
        [FieldOffset(24)] public uint Flags;
    }

    /// <summary>The rows of where in its clip a creature is (since mod API 0.2.80 (0.2.0-dev.33.37); the table is 632 bytes with
    /// them). A table of its own: <see cref="Services.Get{T}"/> refuses one smaller than the type, and the rows above stay
    /// reachable without these.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 632)]
    public struct TimeTable
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(616)] public delegate* unmanaged[Cdecl]<uint, ClipTime*, int> TimeGet;
        [FieldOffset(624)] public delegate* unmanaged[Cdecl]<uint, ClipTime*, int> ScreenTimeGet;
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

    /// <summary>The table with where in its clip a creature is, or null: no kiln.creatures, or one older than
    /// 0.2.0-dev.33.37.</summary>
    public static TimeTable* GetTimes() => Services.Get<TimeTable>(Service, Version);
}
