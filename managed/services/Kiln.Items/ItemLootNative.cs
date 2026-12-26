// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The loot members appended to kiln.items v9 (kiln_items.h, offsets 440..496; table size 504).</summary>
internal static unsafe class ItemLootNative
{
    internal const uint CanFilterGround = 1, CanFilterContainers = 2, CanReach = 4, CanInstant = 8, CanKnowledge = 16;
    internal const uint Pending = 0xffffffffu;
    internal const int LeftKept = 32, KnowledgeRoom = 32;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rule
    {
        internal uint Size, Sources, Categories, Rarities, Counted, TakeUpTo, ItemCount, NodeCount, ExceptCount, BelowLevel;
        internal uint* Items;
        internal uint* Nodes;
        internal uint* Except;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Player
    {
        internal uint Size, Instant;
        internal float Loose, Corpses, Chests, Plants;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Left
    {
        internal uint Item, Source, Why, Rule;
        internal ulong Filter, Step;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Knowledge
    {
        internal uint Id, Type, Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal ItemsNative.TableWithPerkSlots Prefix;
        internal void* ConfigsRead;
        internal void* ConfigsWrite;
        internal delegate* unmanaged[Cdecl]<uint> Status;
        internal delegate* unmanaged[Cdecl]<ulong, uint, Rule*, uint, ulong*, int> FilterAdd;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, int> FilterEnd;
        internal delegate* unmanaged[Cdecl]<ulong, uint, Player*, int> PlayerSet;
        internal delegate* unmanaged[Cdecl]<uint, Left*, uint, uint> LeftOf;
        internal delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, uint, uint*, uint, uint*, uint*, int> JudgeContainer;
        internal delegate* unmanaged[Cdecl]<ulong, uint, uint, ulong*, int> KnowledgeAsk;
        internal delegate* unmanaged[Cdecl]<ulong, Knowledge*, uint, uint*, int> KnowledgeTake;
    }

    /// <summary>The table with the loot members, or null (an older Kiln).</summary>
    internal static Table* Get(ItemsNative.Table* t)
    {
        if (t == null || t->Header.Version < 9 || t->Header.Size < sizeof(Table)) return null;
        return (Table*)t;
    }
}
