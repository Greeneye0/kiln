// SPDX-License-Identifier: MIT
// The mirrors of kiln.map's slots since Kiln 1.0 (kiln#453, native/core/abi/services/kiln_map.h "map.hold" to "map.players";
// KILN_MAP_V7_SIZE): the held map, the selected marker, the hover card, looks, filters and player arrows. A table of its
// own after MapPanRead.Table, so that the earlier mirrors stay as they are; an older kiln-core has a smaller header.size
// and every member of these answers "unavailable" there. Testable: MapCanvasNative.TableOverride (a fake table).
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class MapHoldNative
{
    // kiln-game-value: not a game value: kiln.map's own numbers (KILN_MAP_* in kiln_map.h), never the game's
    public const uint KindInput = 1, KindPoint = 2;
    public const uint StateOff = 0, StateNone = 1, StateActive = 2, StateWaiting = 3;  // kiln-game-value: not a game value: KILN_MAP_HOLD_* in kiln_map.h
    public const uint MarkerFound = 1, MarkerPlace = 2;
    public const uint LookFogColour = 1, LookFogOpacity = 2, LookOwnArrow = 4, LookOtherArrows = 8, LookTerrain = 16;
    public const uint WhyNotOpen = 2, WhyBusy = 5, WhyNotSeen = 7;
    public const uint PlayerOwn = 1, PlayerAtMarker = 2;
    public const int TitleBytes = 160, TextBytes = 512, FilterMax = 40, PlayerMax = 128;

    [StructLayout(LayoutKind.Sequential)]
    public struct Marker
    {
        public uint Flags, Type, Id, Name;
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Pick
    {
        public uint Size, Type, Marker;
        public float Radius;
        public double X, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HoldInfo
    {
        public uint Size, Kind, State, Holds;
        public ulong Owner, Frames;
        public Pick Pick;
        public fixed byte Reason[MapNative.ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Selection
    {
        public uint Size, Menu;
        public Marker Selected;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Card
    {
        public uint Size, Reserved;
        public Marker Marker;
        public fixed byte Title[TitleBytes];
        public fixed byte Text[TextBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Look
    {
        public uint Size, Flags;
        public float FogRed, FogGreen, FogBlue, FogOpacity;
        public uint OwnArrow, OtherArrows;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LookInfo
    {
        public uint Size, Available, Looks, Reserved;
        public ulong Owner;
        public fixed ulong Showing[4];
        public Look Look;
        public fixed byte Reason[MapNative.ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Filter
    {
        public uint Type;
        public byte Category, On;
        public ushort Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Player
    {
        public uint Flags;
        public float OffsetX, OffsetY;
        public uint Reserved;
        public double X, Y, Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public MapPanRead.Table Base;  // 0..223: with pan_limit_info
        public delegate* unmanaged[Cdecl]<ulong, Pick*, ulong*, int> Hold;  // 224
        public delegate* unmanaged[Cdecl]<ulong, int> HoldRemove;
        public delegate* unmanaged[Cdecl]<ulong, HoldInfo*, int> ReadHold;
        public delegate* unmanaged[Cdecl]<Selection*, int> Selected;
        public delegate* unmanaged[Cdecl]<ulong, Pick*, uint*, int> Select;
        public delegate* unmanaged[Cdecl]<Card*, int> ReadCard;
        public delegate* unmanaged[Cdecl]<ulong, Look*, ulong*, int> LookSet;
        public delegate* unmanaged[Cdecl]<ulong, int> LookRemove;
        public delegate* unmanaged[Cdecl]<ulong, LookInfo*, int> ReadLook;
        public delegate* unmanaged[Cdecl]<Filter*, uint, uint*, int> Filters;
        public delegate* unmanaged[Cdecl]<Player*, uint, uint*, int> Players;  // 304
    }

    /// <summary>kiln.map's table with these slots, or null: none, a server's, or one older than 1.0.</summary>
    public static Table* T
    {
        get
        {
            var t = (Table*)MapPanRead.T;
            return t != null && t->Base.Base.Header.Size >= (uint)sizeof(Table) && t->Hold != null && t->Players != null ? t : null;
        }
    }

    /// <summary>Why these slots are not usable here; "" when they are.</summary>
    public static string Missing(string what)
    {
        var why = MapCanvasNative.Missing(what);
        return why.Length > 0 ? why : T != null ? "" : $"this kiln-core's kiln.map has no {what} (they need Kiln 1.0 or later)";
    }

    /// <summary>The refusal of a read that only the game's main thread may make.</summary>
    public static InvalidOperationException NotMainThread(string api) =>
        new($"{api} runs on the game's main thread (a mod tick, Client.Post or a map callback)");
}
